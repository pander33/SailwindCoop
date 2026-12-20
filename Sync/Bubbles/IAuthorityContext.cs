namespace SailwindCoop.Sync
{
    /// <summary>
    /// Separates world ownership (economy, registry, persistence) from per-bubble physical simulation.
    /// A client without a current assignment has no authority over networked simulation.
    /// </summary>
    public interface IAuthorityContext
    {
        bool IsDedicatedClient { get; }
        bool IsWorldAuthority { get; }
        bool HasBubbleAssignment { get; }
        uint ActiveBubbleId { get; }
        uint ActiveBubbleEpoch { get; }
        bool IsBubbleLeader { get; }

        bool SimulatesBoat(ushort boatIndex);
        bool DrivesRemoteBoat(ushort boatIndex);
        bool SimulatesItem(uint itemId, ushort supportBoatIndex);
    }
}
