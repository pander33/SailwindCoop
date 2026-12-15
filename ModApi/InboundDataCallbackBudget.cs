namespace SailwindCoop.ModApi
{
    // Tracks only accepted incoming packet/stream delivery. Startup can temporarily
    // reorder callbacks, so the owner resets this only when draining or tearing down.
    internal sealed class InboundDataCallbackBudget
    {
        private readonly int _maxCallbacks;
        private readonly int _maxBytes;
        private int _callbacks;
        private int _bytes;

        public InboundDataCallbackBudget(int maxCallbacks, int maxBytes)
        {
            _maxCallbacks = maxCallbacks;
            _maxBytes = maxBytes;
        }

        public bool CanReserve(long bytes) =>
            _callbacks < _maxCallbacks && bytes >= 0 && bytes <= _maxBytes - _bytes;

        public bool TryReserve(int bytes)
        {
            if (!CanReserve(bytes)) return false;
            _callbacks++;
            _bytes += bytes;
            return true;
        }

        public void Reset()
        {
            _callbacks = 0;
            _bytes = 0;
        }
    }
}
