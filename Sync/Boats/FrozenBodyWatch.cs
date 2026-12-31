namespace SailwindCoop.Sync
{
    /// <summary>Notices a ship this player simulates whose body stays kinematic: it is published as standing still.
    /// Reports once per freeze and once when it ends, so a long one does not fill the log.</summary>
    internal struct FrozenBodyWatch
    {
        internal const float Limit = 2f, DockLimit = 6f; // a dock retry may hold the body for 4.5 s

        private bool _frozen, _reported;
        private float _last, _held;
        private const float MaxGap = .5f; // a pause or a loading screen between two samples is not a freeze

        /// <summary>True when a line is due. <paramref name="seconds"/> is how long the body has been frozen.</summary>
        internal bool Observe(bool frozen, float now, float limit, out bool ended, out float seconds)
        {
            ended = !frozen;
            if (_frozen) _held += System.Math.Min(now - _last, MaxGap);
            _last = now;
            seconds = _held;
            if (!frozen)
            {
                bool due = _reported;
                this = default;
                return due;
            }
            _frozen = true;
            if (_reported || seconds < limit) return false;
            _reported = true;
            return true;
        }
    }
}
