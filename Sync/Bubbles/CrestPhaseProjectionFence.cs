namespace SailwindCoop.Sync
{
    // Defined in the renderer's time coordinate. A scene that has projected
    // phases must never switch back to hard copies, even after its clocks agree.
    internal struct CrestPhaseProjectionFence
    {
        private const float ProjectionAgeSec = 3.5f;
        // The ordinary source refreshes every five seconds.
        private const float LegacySampleAgeSec = 11f;

        private float _watermark, _lastProjectedAt;
        private double _bias;
        private WaveScope _primary, _projectedFrom;

        private readonly struct WaveScope
        {
            private readonly uint _bubble, _epoch;
            internal readonly uint Leader;

            internal WaveScope(uint bubble, uint epoch, uint leader)
            { _bubble = bubble; _epoch = epoch; Leader = leader; }

            internal bool Matches(WaveScope other) =>
                _bubble == other._bubble && _epoch == other._epoch && Leader == other.Leader;
        }
        private float[][] _legacyPhases;
        private float _legacyAt, _legacyOriginX, _legacyOriginZ;

        internal bool HasProjection { get; private set; }

        internal bool ObserveNativeTime(float time)
        {
            if (!(time >= _watermark && time <= float.MaxValue)) return false;
            _watermark = time;
            return true;
        }

        internal bool SetPrimary(uint bubble, uint epoch, uint leader)
        {
            var next = new WaveScope(bubble, epoch, leader);
            if (_primary.Matches(next)) return false;
            _primary = next;
            _legacyPhases = null;
            return true;
        }

        internal void Record(float localNow, double bias, uint bubble, uint epoch, uint leader)
        {
            HasProjection = true;
            _lastProjectedAt = localNow;
            _bias = bias;
            _projectedFrom = new WaveScope(bubble, epoch, leader);
        }

        private bool RecentForPrimary(float now) => HasProjection &&
            _primary.Leader != 0u && _primary.Matches(_projectedFrom) &&
            now - _lastProjectedAt >= 0f && now - _lastProjectedAt <= ProjectionAgeSec;

        internal double TargetInNativeBasis(float rawTarget, float now) =>
            rawTarget - (RecentForPrimary(now) ? _bias : 0d);

        internal void QueueLegacyPhases(float now, float[][] phases, float sourceOriginX, float sourceOriginZ)
        {
            if (!HasProjection || _primary.Leader == 0u) return;
            _legacyPhases = phases;
            _legacyAt = now;
            _legacyOriginX = sourceOriginX;
            _legacyOriginZ = sourceOriginZ;
        }

        internal bool TryGetLegacyTarget(float now, double rawClockError, out float[][] phases,
            out float sourceOriginX, out float sourceOriginZ)
        {
            phases = null;
            sourceOriginX = sourceOriginZ = 0f;
            if (_legacyPhases == null || RecentForPrimary(now) || !(System.Math.Abs(rawClockError) < .05d))
                return false;
            if (!(now - _legacyAt >= 0f && now - _legacyAt <= LegacySampleAgeSec))
            {
                _legacyPhases = null;
                return false;
            }
            phases = _legacyPhases;
            sourceOriginX = _legacyOriginX;
            sourceOriginZ = _legacyOriginZ;
            return true;
        }

        internal void FinishLegacyTarget() => _legacyPhases = null;

        internal void Clear(bool keepPrimary = false)
        {
            var primary = _primary;
            this = default;
            if (keepPrimary) _primary = primary;
        }
    }
}
