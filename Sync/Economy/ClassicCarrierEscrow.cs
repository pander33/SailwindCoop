using System;
using System.Collections.Generic;
using System.Globalization;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // Fees that older versions set aside for a cart order the Classic host never confirmed. No host
    // can confirm or refund them now, so the profile keeps every row exactly as it was written.
    internal sealed class ClassicCarrierEscrow
    {
        private const string Prefix = "SailwindCoop.ClassicCarrierEscrow.v1.";
        private readonly Dictionary<string, ClassicCarrierMessage> _pending = new Dictionary<string, ClassicCarrierMessage>();

        private static string Key(ulong host, ulong actor, Guid world) =>
            Prefix + host.ToString(CultureInfo.InvariantCulture) + "." +
            actor.ToString(CultureInfo.InvariantCulture) + "." + world.ToString("N");

        private static string LanKey(string host, string actor, Guid world) =>
            host != actor && PublicKey(host) && PublicKey(actor)
                ? Prefix + "lan." + host + "." + actor + "." + world.ToString("N") : null;

        private static bool PublicKey(string key)
        {
            if (key.Length != 64) return false;
            foreach (char c in key)
                if ((c < '0' || c > '9') && (c < 'a' || c > 'f')) return false;
            return true;
        }

        internal static bool StripFromGuestSnapshot(Dictionary<string, string> data)
        {
            if (data == null) return false;
            var keys = new List<string>();
            foreach (var key in data.Keys)
                if (key.StartsWith(Prefix, StringComparison.Ordinal)) keys.Add(key);
            foreach (var key in keys) data.Remove(key);
            return keys.Count != 0;
        }

        internal void SaveProfile(Dictionary<string, string> data)
        {
            foreach (var row in _pending) data[row.Key] = Convert.ToBase64String(row.Value.Encode().Payload);
        }

        internal void LoadProfile(Dictionary<string, string> data)
        {
            _pending.Clear();
            if (data == null) return;
            foreach (var row in data)
            {
                if (!row.Key.StartsWith(Prefix, StringComparison.Ordinal)) continue;
                var scope = row.Key.Substring(Prefix.Length).Split('.');
                string key = null;
                if (!Guid.TryParseExact(scope[scope.Length - 1], "N", out var world))
                    throw new FormatException("Invalid Classic personal carrier world.");
                if (scope.Length == 4 && scope[0] == "lan")
                    key = LanKey(scope[1], scope[2], world);
                else if (scope.Length == 3 && ulong.TryParse(scope[0], NumberStyles.None, CultureInfo.InvariantCulture, out ulong host) &&
                    ulong.TryParse(scope[1], NumberStyles.None, CultureInfo.InvariantCulture, out ulong actor) &&
                    host != 0 && actor != 0 && host != actor)
                    key = Key(host, actor, world);
                if (key != row.Key) throw new FormatException("Invalid Classic personal carrier escrow owner.");
                ClassicCarrierMessage terms;
                try
                {
                    if (row.Value == null || row.Value.Length > 100) throw new FormatException("Invalid escrow length.");
                    terms = ClassicCarrierMessage.Decode(new WorldAdminEnvelopeMsg
                    {
                        SubType = (ushort)WorldAdminSubType.ClassicCarrierTransactions,
                        Payload = Convert.FromBase64String(row.Value)
                    });
                }
                catch (FormatException) { terms = null; }
                if (terms?.Personal != true || terms.Step != ClassicCarrierStep.Confirm || terms.World != world)
                    throw new FormatException("Invalid Classic personal carrier escrow; do not overwrite the character profile.");
                _pending.Add(key, terms);
            }
        }
    }
}
