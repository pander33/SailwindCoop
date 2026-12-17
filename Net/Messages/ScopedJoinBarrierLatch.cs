namespace SailwindCoop.Net
{
    // Reliable ordering proves one prefix on each lane, not "largest seq seen".
    // Allow markers to race each other and the fence across independent lanes.
    internal sealed class ScopedJoinBarrierLatch
    {
        private readonly uint[] _seen = new uint[3];
        private uint _subscription;

        internal bool Record(byte channel, uint subscription, byte reportedChannel, uint seq)
        {
            if (channel >= _seen.Length || reportedChannel != channel || subscription == 0u || seq == 0u ||
                (_subscription != 0u && _subscription != subscription) ||
                (_seen[channel] != 0u && _seen[channel] != seq))
                return false;
            _subscription = subscription;
            _seen[channel] = seq;
            return true;
        }

        internal bool AfterMarker(byte channel) => channel < _seen.Length && _seen[channel] != 0u;
        internal bool IsComplete(ScopedJoinFence fence) => fence.IsValid &&
            _subscription == fence.Key.Subscription && _seen[0] == fence.Interactive &&
            _seen[1] == fence.Market && _seen[2] == fence.Bulk;

        internal void Clear()
        {
            _subscription = 0u;
            System.Array.Clear(_seen, 0, _seen.Length);
        }
    }
}
