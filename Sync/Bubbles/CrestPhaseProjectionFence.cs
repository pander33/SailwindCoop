namespace SailwindCoop.Sync
{
    // Defined in the renderer's time coordinate. Survives routing changes
    // inside one OceanRenderer, but never a replacement of the scene.
    internal struct CrestPhaseProjectionFence
    {
        private float _watermark, _lastProjectedAt;
        private double _bias;
        internal bool HasProjection { get; private set; }

        internal bool ObserveNativeTime(float time)
        {
            if (!(time >= _watermark && time <= float.MaxValue)) return false;
            _watermark = time;
            return true;
        }

        internal void Record(float localNow, double bias)
        {
            HasProjection = true;
            _lastProjectedAt = localNow;
            _bias = bias;
        }

        internal bool Recent(float now) => HasProjection && now - _lastProjectedAt <= 3.5f;
        internal double TargetInNativeBasis(float rawTarget, float now) => rawTarget - (Recent(now) ? _bias : 0d);

        internal bool AllowLegacyPhases(float now, double rawClockError)
        {
            if (!HasProjection) return true;
            // Old frames have neither a source nor a time basis. Even after
            // the atomic target expires, don't overwrite its projected phases
            // until the unprojected clock has actually caught up.
            if (Recent(now) || !(System.Math.Abs(rawClockError) < .05d)) return false;
            HasProjection = false;
            _bias = 0d;
            return true;
        }

        internal void Clear() => this = default;
    }
}
