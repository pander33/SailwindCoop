using System;

namespace SailwindCoop.WorldServer
{
    internal sealed class HostCrewRecord
    {
        internal const string Key = "host_crew";
        internal Guid CrewId, OwnerPlayerId;

        internal static HostCrewRecord Read(WorldDatabase db)
        {
            if (db == null || !db.Sidecars.TryGetValue(Key, out var bytes) ||
                bytes == null || bytes.Length != 33 || bytes[0] != 1 ||
                !db.Sidecars.TryGetValue(EmbeddedWorldOrigin.SidecarKey, out var provenance) ||
                !EmbeddedWorldOrigin.TryDecode(provenance, out var origin))
                return null;
            var owner = new byte[16];
            var crew = new byte[16];
            Array.Copy(bytes, 1, owner, 0, 16);
            Array.Copy(bytes, 17, crew, 0, 16);
            var result = new HostCrewRecord { OwnerPlayerId = new Guid(owner), CrewId = new Guid(crew) };
            return origin.OwnerPlayerId == result.OwnerPlayerId && origin.WorldId.ToString("N") == db.WorldId &&
                origin.Epoch == db.WorldEpoch ? result : null;
        }

        internal static void Record(WorldDatabase db, Guid owner, Guid crew)
        {
            var bytes = new byte[33];
            bytes[0] = 1;
            Array.Copy(owner.ToByteArray(), 0, bytes, 1, 16);
            Array.Copy(crew.ToByteArray(), 0, bytes, 17, 16);
            db.Sidecars[Key] = bytes;
        }

        internal static bool IsPendingOwner(WorldDatabase db, Guid owner) =>
            Read(db) is HostCrewRecord mark && mark.CrewId == Guid.Empty && mark.OwnerPlayerId == owner;

        // Starter contents may arrive while the owner is still recovering a partial import.
        internal static bool UsesCrewItemAccess(WorldDatabase db, Guid crew)
        {
            var mark = Read(db);
            return crew != Guid.Empty && mark != null && (mark.CrewId == crew ||
                (mark.CrewId == Guid.Empty && db.Players.TryGetValue(mark.OwnerPlayerId, out var owner) && owner.CrewId == crew));
        }

        internal static HostCrewRecord ForCrew(WorldDatabase db, Guid crew) =>
            crew != Guid.Empty && Read(db) is HostCrewRecord mark && mark.CrewId == crew ? mark : null;
    }
}