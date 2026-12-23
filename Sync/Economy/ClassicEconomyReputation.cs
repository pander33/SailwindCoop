using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    // Fee reputation that older versions kept for Steam guests of a Classic host. Worlds hosted then
    // still contain it; nothing reads it any more, and a snapshot for a guest must not carry it.
    internal static class ClassicEconomyReputation
    {
        private const string Prefix = "SailwindCoop.EO.FeeReputation.Steam.";

        internal static bool StripFromGuestSnapshot(Dictionary<string, string> save)
        {
            if (save == null) return false;
            var privateKeys = new List<string>();
            foreach (string key in save.Keys)
                if (key.StartsWith(Prefix, StringComparison.Ordinal)) privateKeys.Add(key);
            foreach (string key in privateKeys) save.Remove(key);
            return privateKeys.Count != 0;
        }
    }
}
