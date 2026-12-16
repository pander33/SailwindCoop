using System;

namespace SailwindCoop.Server.Contracts
{
    /// <summary>A point-in-time server check, not a reservation or a lease.</summary>
    public readonly struct VesselItemFixtureScope
    {
        public readonly Guid ServerRunId, VesselId;
        public readonly ulong WorldEpoch;
        public readonly uint VesselGeneration, LeaderNetId, BubbleId, BubbleEpoch, ModId;

        public VesselItemFixtureScope(Guid serverRunId, ulong worldEpoch, Guid vesselId, uint vesselGeneration,
            uint leaderNetId, uint bubbleId, uint bubbleEpoch, uint modId)
        {
            ServerRunId = serverRunId;
            WorldEpoch = worldEpoch;
            VesselId = vesselId;
            VesselGeneration = vesselGeneration;
            LeaderNetId = leaderNetId;
            BubbleId = bubbleId;
            BubbleEpoch = bubbleEpoch;
            ModId = modId;
        }
    }

    /// <summary>
    /// Optional Dedicated capability. Cast the existing context.Items service to this
    /// interface. This is for trusted server plugins handling an already authenticated
    /// endpoint, not for granting authority or accepting a client-authored result.
    /// </summary>
    public interface IVesselItemFixtureService
    {
        /// <summary>
        /// Capture after the client baseline, on the world thread. Pass the authenticated
        /// sender's ID and the epoch tuple from the time of input, not a freshly looked-up
        /// tuple substituted for a stale request. Do not send the captured scope to clients.
        /// </summary>
        bool TryCaptureScope(uint senderNetId, ulong worldEpoch, uint bubbleId, uint bubbleEpoch, Guid vesselId,
            uint vesselGeneration, out VesselItemFixtureScope scope, out string error);

        /// <summary>Read the current authoritative revision and native fastening bit.</summary>
        bool TryReadNailState(VesselItemFixtureScope scope, uint itemId, out uint revision, out bool nailed, out string error);

        /// <summary>
        /// Compare the item revision and set its native nailed bit in one durable mutation.
        /// Only top-level non-cargo items on this vessel are eligible. No-op requests don't
        /// advance revisions. If the operation is uncertain, read authoritative state.
        /// </summary>
        bool TrySetNailed(VesselItemFixtureScope scope, uint itemId, uint expectedRevision, bool nailed,
            out uint revision, out string error);
    }
}
