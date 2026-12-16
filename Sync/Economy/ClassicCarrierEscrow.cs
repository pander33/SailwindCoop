using System;
using System.Collections.Generic;
using System.Globalization;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // One profile-bound reservation per authenticated (host, actor, world).
    // Refunds are authorized only by durable terminal receipts for the exact offer.
    internal sealed class ClassicCarrierEscrow
    {
        private const string Prefix = "SailwindCoop.ClassicCarrierEscrow.v1.";
        private readonly Dictionary<string, ClassicCarrierMessage> _pending = new Dictionary<string, ClassicCarrierMessage>();

        private static string Key(ulong host, ulong actor, Guid world) =>
            Prefix + host.ToString(CultureInfo.InvariantCulture) + "." +
            actor.ToString(CultureInfo.InvariantCulture) + "." + world.ToString("N");

        internal ClassicCarrierMessage Find(ulong host, ulong actor, Guid world) =>
            host != 0 && actor != 0 && _pending.TryGetValue(Key(host, actor, world), out var terms) ? terms : null;

        internal bool Reserve(ulong host, ulong actor, ClassicCarrierMessage offer, int[] wallet, Func<bool> save)
        {
            if (host == 0 || actor == 0 || host == actor || offer?.Personal != true || !offer.Valid ||
                offer.Step != ClassicCarrierStep.Offer || !ClassicCarrierAccess.CanPay(offer.Coin, offer.Fee, wallet)) return false;
            string key = Key(host, actor, offer.World);
            if (_pending.ContainsKey(key)) return false;
            _pending.Add(key, offer.Copy(ClassicCarrierStep.Confirm));
            wallet[offer.Coin] -= offer.Fee;
            if (Persist(save)) return true;
            wallet[offer.Coin] += offer.Fee;
            _pending.Remove(key);
            return false;
        }

        internal bool Finish(ulong host, ulong actor, ClassicCarrierMessage terminal, int[] wallet, Func<bool> save)
        {
            if (terminal?.Personal != true || !terminal.Valid ||
                (terminal.Step != ClassicCarrierStep.Committed && terminal.Step != ClassicCarrierStep.Refunded)) return false;
            var held = Find(host, actor, terminal.World);
            if (held == null || !held.SamePayment(terminal) || wallet == null || held.Coin >= wallet.Length) return false;
            bool refund = terminal.Step == ClassicCarrierStep.Refunded;
            if (refund && wallet[held.Coin] > int.MaxValue - held.Fee) return false;
            string key = Key(host, actor, held.World);
            _pending.Remove(key);
            if (refund) wallet[held.Coin] += held.Fee;
            if (Persist(save)) return true;
            if (refund) wallet[held.Coin] -= held.Fee;
            _pending.Add(key, held);
            return false;
        }

        private static bool Persist(Func<bool> save)
        {
            try { return save?.Invoke() == true; }
            catch { return false; }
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
                if (scope.Length != 3 || !ulong.TryParse(scope[0], NumberStyles.None, CultureInfo.InvariantCulture, out ulong host) ||
                    !ulong.TryParse(scope[1], NumberStyles.None, CultureInfo.InvariantCulture, out ulong actor) ||
                    host == 0 || actor == 0 || host == actor || !Guid.TryParseExact(scope[2], "N", out var world))
                    throw new FormatException("Invalid Classic personal carrier escrow owner.");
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
                _pending[Key(host, actor, world)] = terms;
            }
        }
    }
}
