using System;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    public sealed partial class MissionSync
    {
        // Exact membership is delivered in the authenticated journal even when canonical
        // mission acceptance is disabled. A missing ACK flag is not a legacy indication.
        internal bool HasExactCargoProjection => _cargoProjection.HasExactItems;

        internal bool HasLegacyCargoJournal(DedicatedClientSession session) =>
            session != null && !session.SupportsCanonicalMissionAcceptV1 && !HasExactCargoProjection &&
            session.SessionId != 0 && _journalCrew != Guid.Empty && session.LatestCrewRoster?.CrewId == _journalCrew &&
            _journalSession == session.SessionId && _journalWorldEpoch == session.WorldEpoch;
    }
}
