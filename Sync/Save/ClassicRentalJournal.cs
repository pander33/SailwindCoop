using System;
using System.Collections.Generic;
using System.Globalization;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    internal static class ClassicRentalJournal
    {
        private const string Prefix = "SailwindCoop.EoRental1.";
        internal const string Lease = Prefix + "active";
        private const int MaxOwnerReceipts = 16;

        internal static string Stamp(ClassicRentalTerms terms) =>
            terms.Ship.ToString(CultureInfo.InvariantCulture) + ":" + terms.Start.ToString(CultureInfo.InvariantCulture);

        internal static bool Tracked(IDictionary<string, string> data, ClassicRentalTerms terms) =>
            terms.Valid && data != null && data.TryGetValue(Lease, out string marker) && marker == Stamp(terms);

        // Historical EO leases have no Coop marker. Only the authenticated host
        // may settle one, and an existing but mismatched marker is not legacy.
        internal static bool MaySettle(Dictionary<string, string> data, ClassicRentalTerms terms,
            ClassicRentalAction action, bool localHost)
        {
            if (!terms.Valid) return terms.Equals(default) && action == ClassicRentalAction.Rent;
            if (action == ClassicRentalAction.Rent) return false;
            return Tracked(data, terms) || (localHost && action == ClassicRentalAction.Return &&
                (data == null || !data.ContainsKey(Lease)));
        }

        private static string Owner(ulong steam) => Prefix + steam.ToString("x16", CultureInfo.InvariantCulture) + ".";

        internal static ClassicRentalMessage Read(IDictionary<string, string> data, ulong steam, ClassicRentalMessage request)
        {
            if (data == null || request == null || !data.TryGetValue(Owner(steam) + request.Request.ToString("N"), out string raw) ||
                string.IsNullOrEmpty(raw) || raw.Length > 200) return null;
            try
            {
                var result = ClassicRentalMessage.Decode(new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.ClassicNativeRental,
                    Payload = Convert.FromBase64String(raw) });
                if (result?.Step != ClassicRentalStep.Applied || !result.ScopeMatches(request) ||
                    request.Step == ClassicRentalStep.Confirm && !result.QuoteMatches(request)) return null;
                return result;
            }
            catch (FormatException) { return null; }
        }

        internal static bool TryStage(Dictionary<string, string> original, int[] wallet, ClassicRentalTerms next,
            ulong steam, ClassicRentalMessage quote, string nativeKey, string nativeReplacement,
            out Dictionary<string, string> data, out int[] coins)
        {
            data = null; coins = null;
            if (original == null || wallet == null || quote == null || quote.Coin < 0 ||
                quote.Coin >= Math.Min(4, wallet.Length) || string.IsNullOrEmpty(nativeReplacement) ||
                string.IsNullOrEmpty(nativeKey) || (quote.Action == ClassicRentalAction.Return
                    ? !next.Equals(default) : !next.Valid || !next.Equals(quote.Terms)) ||
                ClassicRentalMessage.Decode(quote.With(ClassicRentalStep.Applied).Encode()) == null) return false;
            long total = (long)wallet[quote.Coin] - quote.Debit;
            if (total < 0 || total > int.MaxValue) return false;
            data = new Dictionary<string, string>(original);
            coins = (int[])wallet.Clone();
            coins[quote.Coin] = (int)total;
            data[nativeKey] = nativeReplacement;
            if (next.Valid) data[Lease] = Stamp(next);
            else data.Remove(Lease);
            Record(data, steam, quote.With(ClassicRentalStep.Applied));
            return true;
        }

        internal static bool StripFromGuestSnapshot(Dictionary<string, string> data)
        {
            if (data == null) return false;
            var keys = new List<string>();
            foreach (string key in data.Keys)
                if (key.StartsWith(Prefix, StringComparison.Ordinal)) keys.Add(key);
            foreach (string key in keys) data.Remove(key);
            return keys.Count != 0;
        }

        internal static void Record(Dictionary<string, string> data, ulong steam, ClassicRentalMessage receipt)
        {
            string owner = Owner(steam);
            var keys = new List<string>();
            foreach (string key in data.Keys)
                if (key.StartsWith(owner, StringComparison.Ordinal)) keys.Add(key);
            // Retention cannot make a confirmation executable: an unexpired new
            // server offer token is always required, even for an old id.
            for (int i = 0; i <= keys.Count - MaxOwnerReceipts; i++) data.Remove(keys[i]);
            data[owner + receipt.Request.ToString("N")] = Convert.ToBase64String(receipt.Encode().Payload);
        }
    }
}