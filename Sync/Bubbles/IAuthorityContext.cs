namespace SailwindCoop.Sync
{
    /// <summary>
    /// Separates world ownership (economy, registry, persistence) from per-bubble physical simulation.
    /// In legacy PeerHost compatibility mode (no active bubble assignment), delegates directly to host/client role.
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
