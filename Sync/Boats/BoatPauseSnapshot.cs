namespace SailwindCoop.Sync
{
    /// <summary>A paused hull owes a stop pose when it becomes eligible for its current bubble.</summary>
    internal struct BoatPauseSnapshot
    {
        private bool _sent;
        private uint _bubbleId, _bubbleEpoch;

        internal bool ShouldSend(bool eligible, uint bubbleId, uint bubbleEpoch)
        {
            if (!eligible)
            {
                _sent = false;
                return false;
            }
            return !_sent || _bubbleId != bubbleId || _bubbleEpoch != bubbleEpoch;
        }

        internal void MarkSent(uint bubbleId, uint bubbleEpoch)
        {
            _sent = true;
            _bubbleId = bubbleId;
            _bubbleEpoch = bubbleEpoch;
        }
    }
}
