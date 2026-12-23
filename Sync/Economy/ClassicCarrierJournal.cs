using System;
using System.Collections.Generic;
using System.Globalization;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // Steam remains decimal exactly as serialized in v1. A LAN participant
    // is a pair, not a local network ID. Both keys must be canonical.
    internal readonly struct ClassicCarrierAccount
    {
        internal readonly string Scope;
        internal readonly ulong Steam;
        internal bool Lan => Steam == 0 && Scope != null;
        internal bool Valid => Scope != null;

        private ClassicCarrierAccount(string scope, ulong steam) { Scope = scope; Steam = steam; }

        public static implicit operator ClassicCarrierAccount(ulong steam) =>
            steam == 0 ? default : new ClassicCarrierAccount(steam.ToString(CultureInfo.InvariantCulture), steam);

        private static bool PublicKey(string key)
        {
            if (key == null || key.Length != 64) return false;
            foreach (char c in key)
                if ((c < '0' || c > '9') && (c < 'a' || c > 'f')) return false;
            return true;
        }

        internal static ClassicCarrierAccount Pair(string host, string actor) =>
            host != actor && PublicKey(host) && PublicKey(actor) ?
                new ClassicCarrierAccount("lan." + host + "." + actor, 0) : default;
    }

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
