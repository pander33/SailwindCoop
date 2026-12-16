using System;
using System.Collections.Generic;
using System.Globalization;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // Only the Classic host's world save is authoritative; guest snapshots strip this ledger.
    internal static class ClassicCarrierJournal
    {
        private const string Prefix = "SailwindCoop.ClassicCarrier.v1.";
        internal const int Limit = 4096;
        private static string World(Guid world) => Prefix + world.ToString("N") + ".";
        private static string Actor(Guid world, ulong steam) => World(world) + steam.ToString(CultureInfo.InvariantCulture) + ".";
        private static string Key(Guid world, ulong steam, Guid order) => Actor(world, steam) + order.ToString("N");

        internal static bool Available(Dictionary<string, string> save, Guid world)
        {
            if (save == null || world == Guid.Empty) return false;
            int count = 0;
            string prefix = World(world);
            foreach (var key in save.Keys)
                if (key.StartsWith(prefix, StringComparison.Ordinal) && ++count >= Limit) return false;
            return true;
        }

        internal static bool CanAppend(Dictionary<string, string> save, ulong steam, ClassicCarrierMessage order) =>
            steam != 0 && order.Valid && Available(save, order.World) &&
            !save.ContainsKey(Key(order.World, steam, order.Order));

        internal static string Put(Dictionary<string, string> save, ulong steam, ClassicCarrierMessage order)
        {
            string key = Key(order.World, steam, order.Order);
            if (steam == 0 || !order.Valid || save.ContainsKey(key)) throw new InvalidOperationException("Duplicate carrier receipt.");
            save.Add(key, Convert.ToBase64String(order.Copy(ClassicCarrierStep.Committed).Encode().Payload));
            save[Actor(order.World, steam) + "latest"] = order.Order.ToString("N");
            return key;
        }

        internal static bool CanTransitionPersonal(Dictionary<string, string> save, ulong steam,
            ClassicCarrierMessage terms, ClassicCarrierStep step)
        {
            if (terms?.Personal != true || !terms.Valid) return false;
            if (step == ClassicCarrierStep.Offer) return CanAppend(save, steam, terms);
            if (step != ClassicCarrierStep.Committed && step != ClassicCarrierStep.Refunded) return false;
            var prior = Find(save, terms.World, steam, terms.Order);
            return prior?.Step == ClassicCarrierStep.Offer && terms.SamePayment(prior);
        }

        internal static void RecordPersonal(Dictionary<string, string> save, ulong steam,
            ClassicCarrierMessage terms, ClassicCarrierStep step)
        {
            if (!CanTransitionPersonal(save, steam, terms, step))
                throw new InvalidOperationException("Invalid personal carrier receipt transition.");
            save[Key(terms.World, steam, terms.Order)] = Convert.ToBase64String(terms.Copy(step).Encode().Payload);
        }

        internal static bool IsSaved(Dictionary<string, string> saved, string key) => saved != null && saved.ContainsKey(key);
        internal static ClassicCarrierMessage Find(Dictionary<string, string> save, Guid world, ulong steam, Guid order) =>
            steam != 0 && save != null && save.TryGetValue(Key(world, steam, order), out var raw) ? Read(raw, world, order) : null;

        internal static ClassicCarrierMessage Latest(Dictionary<string, string> save, Guid world, ulong steam)
        {
            if (steam == 0 || save == null || !save.TryGetValue(Actor(world, steam) + "latest", out var raw) ||
                !Guid.TryParseExact(raw, "N", out var order)) return null;
            return Find(save, world, steam, order);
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
