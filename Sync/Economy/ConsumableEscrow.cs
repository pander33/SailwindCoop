using System;
using System.Collections.Generic;
using System.Globalization;

namespace SailwindCoop.Sync
{
    // One unresolved Classic personal payment per world; written only to the local guest profile.
    // Reconnect queries the receipt; it never resubmits an uncertain purchase.
    internal sealed class ConsumableEscrow
    {
        private const string Prefix = "SailwindCoop.Consumable.Escrow.";
        private readonly Dictionary<Guid, Payment> _payments = new Dictionary<Guid, Payment>();
        internal sealed class Payment
        {
            public Guid Request;
            public int Currency;
            public int Amount;
        }
        internal Payment Find(Guid world) => _payments.TryGetValue(world, out var p) ? p : null;
        internal bool Reserve(Guid world, Guid request, int currency, int amount, int[] wallet, Func<bool> save)
        {
            if (world == Guid.Empty || request == Guid.Empty || _payments.ContainsKey(world) ||
                wallet == null || currency < 0 || currency >= wallet.Length || amount <= 0 ||
                wallet[currency] < amount || save == null) return false;
            _payments.Add(world, new Payment { Request = request, Currency = currency, Amount = amount });
            wallet[currency] -= amount;
            if (Persist(save)) return true;
            wallet[currency] += amount;
            _payments.Remove(world);
            return false;
        }
        internal bool Complete(Guid world, Guid request, bool approved, int[] wallet, Func<bool> save)
        {
            var payment = Find(world);
            if (payment == null || payment.Request != request || save == null) return false;
            if (!approved && (wallet == null || payment.Currency >= wallet.Length ||
                wallet[payment.Currency] > int.MaxValue - payment.Amount)) return false;
            _payments.Remove(world);
            if (!approved) wallet[payment.Currency] += payment.Amount;
            if (Persist(save)) return true;
            if (!approved) wallet[payment.Currency] -= payment.Amount;
            _payments.Add(world, payment);
            return false;
        }
        private static bool Persist(Func<bool> save)
        {
            try { return save(); }
            catch { return false; }
        }
        internal void SaveProfile(Dictionary<string,string> data)
        {
            foreach (var row in _payments)
            {
                var p = row.Value;
                data[Prefix + row.Key.ToString("N")] = p.Request.ToString("N") + "," +
                    p.Currency.ToString(CultureInfo.InvariantCulture) + "," + p.Amount.ToString(CultureInfo.InvariantCulture);
            }
        }
        internal void LoadProfile(Dictionary<string,string> data)
        {
            _payments.Clear();
            if (data == null) return;
            foreach (var row in data)
            {
                if (!row.Key.StartsWith(Prefix, StringComparison.Ordinal) ||
                    !Guid.TryParseExact(row.Key.Substring(Prefix.Length), "N", out var world) || world == Guid.Empty) continue;
                var parts = (row.Value ?? "").Split(',');
                if (parts.Length == 3 && Guid.TryParseExact(parts[0], "N", out var id) && id != Guid.Empty &&
                    int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int currency) && currency <= 3 &&
                    int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out int amount) && amount > 0)
                    _payments[world] = new Payment { Request = id, Currency = currency, Amount = amount };
            }
        }
    }
}
