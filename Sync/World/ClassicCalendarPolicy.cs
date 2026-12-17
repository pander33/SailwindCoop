namespace SailwindCoop.Sync
{
    // One instance per Classic client session. The loaded native save already
    // contains its day state; only a subsequent crossing is a new-day event.
    internal struct ClassicCalendarPolicy
    {
        private bool _anchored;

        internal bool TryApply(int currentDay, int hostDay, bool canPlaceSolarClock, out bool newDay)
        {
            newDay = false;
            // Do not move the day independently of its hour (including for
            // the first frame). Photo mode deliberately keeps the hour local.
            if (!canPlaceSolarClock) return false;
            if (!_anchored)
            {
                _anchored = true;
                return true;
            }

            // Sun.Update may have already fired the local transition. Never
            // restore yesterday's clock and replay it, even with a newer packet.
            if (hostDay < currentDay) return false;
            newDay = hostDay > currentDay;
            return true;
        }

        internal void Clear() => _anchored = false;
    }
}
