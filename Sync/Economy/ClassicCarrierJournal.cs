using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    // Receipts of the removed Classic cart checkout. Worlds hosted by older versions still contain
    // them; nothing reads them any more, and a snapshot for a guest must not carry them.
    internal static class ClassicCarrierJournal
    {
        private const string Prefix = "SailwindCoop.ClassicCarrier.v1.";

        internal static bool StripFromGuestSnapshot(Dictionary<string, string> save)
        {
            if (save == null) return false;
            var keys = new List<string>();
            foreach (var key in save.Keys) if (key.StartsWith(Prefix, StringComparison.Ordinal)) keys.Add(key);
            foreach (var key in keys) save.Remove(key);
            return keys.Count != 0;
        }
    }
}
