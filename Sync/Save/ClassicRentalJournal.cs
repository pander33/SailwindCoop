using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    // Receipts and the lease mark of the removed Classic boat rental. Worlds hosted by older versions
    // still contain them; nothing reads them any more, and a snapshot for a guest must not carry them.
    internal static class ClassicRentalJournal
    {
        private const string Prefix = "SailwindCoop.EoRental1.";

        internal static bool StripFromGuestSnapshot(Dictionary<string, string> data)
        {
            if (data == null) return false;
            var keys = new List<string>();
            foreach (string key in data.Keys)
                if (key.StartsWith(Prefix, StringComparison.Ordinal)) keys.Add(key);
            foreach (string key in keys) data.Remove(key);
            return keys.Count != 0;
        }
    }
}
