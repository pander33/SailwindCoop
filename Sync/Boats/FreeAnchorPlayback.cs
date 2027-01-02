using System;

namespace SailwindCoop.Sync
{
    // This is a consumption cursor, not a second clock. The boat (or fallback) supplies the tick.
    internal struct FreeAnchorPlayback
    {
        private bool _played;
        private double _last;

        internal double Select(bool hullReady, double hullTick, double fallbackTick, out bool mayPrune)
        {
            bool qualified = hullReady && !double.IsNaN(hullTick) && !double.IsInfinity(hullTick);
            double candidate = qualified ? hullTick : fallbackTick;
            mayPrune = qualified && (!_played || candidate >= _last);
            if (!_played || candidate > _last) _last = candidate;
            _played = true;
            return _last;
        }

        internal static bool OutsideCable(float separationSq, float paidOut, float maxLength)
        {
            float max = maxLength > .1f ? maxLength : 50f;
            float limit = paidOut <= .001f ? 2.5f : Math.Min(1f, Math.Max(0f, paidOut)) * max + 4f;
            return separationSq > limit * limit;
        }
    }
}
