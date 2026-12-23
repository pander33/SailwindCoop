using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    // Private fields of an older host save are never part of a guest's personal state.
    // Called on the decoded guest copy before merging its own profile, never on a disk save.
    internal static class ClassicGuestSnapshot
    {
        internal static void RemovePrivateEntries(Dictionary<string, string> data)
        {
            data?.Remove(SaveTransferSync.LiveHostSessionModKey);
            ClassicEconomyReputation.StripFromGuestSnapshot(data);
            ClassicCarrierJournal.StripFromGuestSnapshot(data);
            ClassicCarrierEscrow.StripFromGuestSnapshot(data);
            ClassicRentalJournal.StripFromGuestSnapshot(data);
        }
    }
}
