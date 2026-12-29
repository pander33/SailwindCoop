using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    // Native scrape checks follow the last boarded hull. Boarding a different boat must not
    // inherit the previous crew's warning, even within the same minute.
    internal sealed class HullGroundingCooldown
    {
        private const float Period = 60f;
        private readonly List<KeyValuePair<int, float>> _until = new List<KeyValuePair<int, float>>();

        internal bool Ready(int hull, float now)
        {
            foreach (var alarm in _until)
                if (alarm.Key == hull && now < alarm.Value) return false;
            return true;
        }

        internal void MarkSent(int hull, float now)
        {
            // Keep only hulls actually warned within the last minute; no sweep on a normal frame.
            for (int i = _until.Count - 1; i >= 0; --i)
                if (_until[i].Value <= now || _until[i].Key == hull) _until.RemoveAt(i);
            _until.Add(new KeyValuePair<int, float>(hull, now + Period));
        }

        internal void Clear() => _until.Clear();
    }
}
