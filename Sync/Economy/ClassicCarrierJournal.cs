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

    // Only the Classic host's world save is authoritative; guest snapshots strip this ledger.
    internal static class ClassicCarrierJournal
    {
        private const string Prefix = "SailwindCoop.ClassicCarrier.v1.";
        internal const int Limit = 4096;
        private static string World(Guid world) => Prefix + world.ToString("N") + ".";
        private static string Actor(Guid world, ClassicCarrierAccount account) => World(world) + account.Scope + ".";
        private static string Key(Guid world, ClassicCarrierAccount account, Guid order) => Actor(world, account) + order.ToString("N");

        // Do not let LAN offers exhaust the Steam world's original budget.
        // Never evict on a timer: a disconnected guest may already have saved
        // a debit and still need that exact offer to authorize a cancellation.
        internal static bool Available(Dictionary<string, string> save, Guid world, bool lan = false)
        {
            if (save == null || world == Guid.Empty) return false;
            int count = 0;
            string prefix = World(world), lanPrefix = prefix + "lan.";
            foreach (var key in save.Keys)
                if (key.StartsWith(prefix, StringComparison.Ordinal) &&
                    key.StartsWith(lanPrefix, StringComparison.Ordinal) == lan && ++count >= Limit) return false;
            return true;
        }

        internal static bool CanAppend(Dictionary<string, string> save, ClassicCarrierAccount account, ClassicCarrierMessage order) =>
            account.Valid && (!account.Lan || order.Personal) && order.Valid && Available(save, order.World, account.Lan) &&
            !save.ContainsKey(Key(order.World, account, order.Order));

        internal static string Put(Dictionary<string, string> save, ClassicCarrierAccount account, ClassicCarrierMessage order)
        {
            string key = Key(order.World, account, order.Order);
            if (account.Steam == 0 || !order.Valid || save.ContainsKey(key)) throw new InvalidOperationException("Duplicate carrier receipt.");
            save.Add(key, Convert.ToBase64String(order.Copy(ClassicCarrierStep.Committed).Encode().Payload));
            save[Actor(order.World, account) + "latest"] = order.Order.ToString("N");
            return key;
        }

        internal static bool CanTransitionPersonal(Dictionary<string, string> save, ClassicCarrierAccount account,
            ClassicCarrierMessage terms, ClassicCarrierStep step)
        {
            if (terms?.Personal != true || !terms.Valid) return false;
            if (step == ClassicCarrierStep.Offer) return CanAppend(save, account, terms);
            if (step != ClassicCarrierStep.Committed && step != ClassicCarrierStep.Refunded) return false;
            var prior = Find(save, terms.World, account, terms.Order);
            return prior?.Step == ClassicCarrierStep.Offer && terms.SamePayment(prior);
        }

        internal static void RecordPersonal(Dictionary<string, string> save, ClassicCarrierAccount account,
            ClassicCarrierMessage terms, ClassicCarrierStep step)
        {
            if (!CanTransitionPersonal(save, account, terms, step))
                throw new InvalidOperationException("Invalid personal carrier receipt transition.");
            save[Key(terms.World, account, terms.Order)] = Convert.ToBase64String(terms.Copy(step).Encode().Payload);
        }

        internal static bool IsSaved(Dictionary<string, string> saved, string key) => saved != null && saved.ContainsKey(key);
        internal static ClassicCarrierMessage Find(Dictionary<string, string> save, Guid world, ClassicCarrierAccount account, Guid order) =>
            account.Valid && save != null && save.TryGetValue(Key(world, account, order), out var raw) ? Read(raw, world, order) : null;

        internal static ClassicCarrierMessage Latest(Dictionary<string, string> save, Guid world, ClassicCarrierAccount account)
        {
            if (account.Steam == 0 || save == null || !save.TryGetValue(Actor(world, account) + "latest", out var raw) ||
                !Guid.TryParseExact(raw, "N", out var order)) return null;
            return Find(save, world, account, order);
        }

        private static ClassicCarrierMessage Read(string raw, Guid world, Guid order)
        {
            try
            {
                var result = ClassicCarrierMessage.Decode(new WorldAdminEnvelopeMsg
                {
                    SubType = (ushort)WorldAdminSubType.ClassicCarrierTransactions, Payload = Convert.FromBase64String(raw),
                });
                return result != null && result.World == world && result.Order == order &&
                    (result.Step == ClassicCarrierStep.Committed || (result.Personal &&
                    (result.Step == ClassicCarrierStep.Offer || result.Step == ClassicCarrierStep.Refunded))) ? result : null;
            }
            catch (FormatException) { return null; }
        }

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
