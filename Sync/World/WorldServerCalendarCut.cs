using System;

namespace SailwindCoop.Sync
{
    // Last observed game-time cut, not an extrapolation from local wall time or the photo-mode sun.
    // Main-thread only. Join tickets are scoped to a particular client instance.
    internal sealed class WorldServerCalendarCut
    {
        private object _source;
        private long _ticket, _sequence;
        private double _hours;

        internal void Observe(object source, long ticket, long sequence, int day, float hour)
        {
            if (source == null || ticket <= 0 || sequence < 0 || day < 0 || !(hour >= 0 && hour < 24)) return;
            double hours = day * 24.0 + hour;
            if (ReferenceEquals(_source, source) && _ticket == ticket)
            {
                if (sequence < _sequence) return;
                // An accepted correction or out-of-order calendar reading must not give expired
                // durations back to mods. The next forward sample resumes the same timeline.
                _hours = Math.Max(_hours, hours);
            }
            else
            {
                _source = source;
                _ticket = ticket;
                _hours = hours;
            }
            _sequence = sequence;
        }

        internal bool TryRead(object source, long ticket, bool published, out double hours)
        {
            hours = 0;
            if (!published || source == null || !ReferenceEquals(_source, source) || _ticket != ticket) return false;
            hours = _hours;
            return true;
        }

        internal void Clear()
        {
            _source = null;
            _ticket = _sequence = 0;
            _hours = 0;
        }
    }
}
