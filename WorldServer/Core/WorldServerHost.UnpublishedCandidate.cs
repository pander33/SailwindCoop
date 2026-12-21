namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // Only called by the owning, never-published Continue lease, which has
        // not exposed its transport or host. The initial snapshots can include
        // the factory's permitted startup replay/recovery work; compare at the
        // end of successful Open to detect subsequent advancement.
        internal bool TrySuppressExtraUnpublishedContinueCheckpoint(LiteNetLibWorldTransport exactTransport,
            long initialTick, ulong initialOpId, long initialGeneration)
        {
            if (_disposed || exactTransport == null || !ReferenceEquals(_transport, exactTransport) ||
                !exactTransport.IsIdleUnboundCandidate || _sessionsById.Count != 0 ||
                IsDraining || _shutdownResultHandled || _finalDrainPhase != FinalDrainPhase.NotStarted ||
                Database.ServerTick != initialTick || Wal.LastOperationId != initialOpId ||
                Database.LastOperationId != initialOpId || Checkpoints.CurrentGeneration != initialGeneration)
                return false;
            _skipShutdownCheckpoint = true;
            return true;
        }
    }
}
