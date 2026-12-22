using System;
using System.Collections.Generic;
using Bridge = SailwindCoop.ModBridge.CoopModBridge;

namespace OpenWorldSample
{
    // One projection per network item. The eight-byte on-wire value stays "remaining hours at
    // Capture", as in the original sample. Only the local projection stores a world-time deadline.
    internal sealed class BoundItemTimers
    {
        private readonly Dictionary<uint, double> _due = new Dictionary<uint, double>();
        private readonly Func<double> _worldHours;
        private readonly Func<uint, bool> _tryMark;
        private Func<uint, bool> _isCurrent;
        private readonly Func<string, ushort, Func<uint, bool>> _openView;

        internal BoundItemTimers(Func<double> worldHours, Func<uint, bool> tryMark,
            Func<string, ushort, Func<uint, bool>> openView = null)
        {
            _worldHours = worldHours;
            _tryMark = tryMark;
            _openView = openView ?? Bridge.OpenClockOrderedItemView;
        }

        internal bool Bind(string modGuid, ushort keyId)
        {
            if (!Bridge.HasClockOrderedItemView || !Bridge.BindStateAfterWriteClock(modGuid, Bridge.ScopeItem, keyId,
                k => Capture(k.ItemId), (k, bytes, elapsed) => Apply(k.ItemId, bytes, elapsed), null, Clear)) return false;
            _isCurrent = _openView(modGuid, keyId);
            return _isCurrent != null;
        }

        internal void Clear() { _due.Clear(); }

        internal bool TryStart(uint itemId, double duration)
        {
            if (itemId == 0 || !NonNegative(duration) || duration == 0) return false;
            double now = _worldHours(), due = now + duration;
            // Do not change the local value until the binding accepted this exact item's write.
            if (!NonNegative(now) || !NonNegative(due) || !_tryMark(itemId)) return false;
            _due[itemId] = due;
            return true;
        }

        internal bool TryRead(uint itemId, out double remaining)
        {
            remaining = 0;
            return _isCurrent != null && _isCurrent(itemId) && TryProject(itemId, out remaining);
        }

        private bool TryProject(uint itemId, out double remaining)
        {
            remaining = 0;
            double due;
            if (!_due.TryGetValue(itemId, out due)) return false;
            double now = _worldHours();
            if (!NonNegative(now)) return false;
            remaining = Math.Max(0, due - now);
            return true;
        }

        private byte[] Capture(uint itemId)
        {
            double remaining;
            if (!TryProject(itemId, out remaining))
                throw new InvalidOperationException("Cannot capture an item timer without its world clock and projection.");
            return BitConverter.GetBytes(remaining);
        }

        private void Apply(uint itemId, byte[] bytes, double elapsed)
        {
            if (bytes == null) { _due.Remove(itemId); return; }
            if (bytes.Length != sizeof(double) || !NonNegative(elapsed))
                throw new FormatException("Invalid item timer payload or elapsed game hours.");
            double atWrite = BitConverter.ToDouble(bytes, 0), now = _worldHours();
            if (!NonNegative(atWrite)) throw new FormatException("Invalid item timer duration.");
            if (!NonNegative(now)) throw new InvalidOperationException("The item timer world clock is unavailable.");
            // The binding already measured the time since capture, including sleep or time away.
            // Anchor that result once. Further reads and late captures advance from the same deadline.
            double due = now + (atWrite - elapsed);
            if (double.IsInfinity(due) || double.IsNaN(due)) throw new FormatException("Invalid item timer deadline.");
            _due[itemId] = due;
        }

        private static bool NonNegative(double value)
        {
            return value >= 0 && !double.IsInfinity(value);
        }
    }
}
