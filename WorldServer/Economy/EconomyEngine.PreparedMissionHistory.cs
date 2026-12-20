using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        private const uint PreparedHistoryFactsV1 = 0x31464D50; // PMF1

        internal byte[] PreparedHistoryFor(Guid player)
        {
            if (_db.Players.TryGetValue(player, out var p) && p.PreparedFreightHistory != null) return p.PreparedFreightHistory;
            return new PreparedMissionBook().Encode();
        }

        // Retain the original canonical payout facts. The optional trailer only
        // adds day and name metadata for the private display history.
        private static void WritePreparedHistoryFacts(BinaryWriter w, PreparedDelivery delivery)
        {
            if (delivery.HistoryDay <= 0 || string.IsNullOrEmpty(delivery.HistoryDestination)) return;
            w.Write(PreparedHistoryFactsV1);
            w.Write(delivery.HistoryDay);
            PreparedMissionBook.WriteName(w, delivery.HistoryDestination);
        }

        private static void ReadPreparedHistoryFacts(BinaryReader r, PreparedDelivery delivery)
        {
            if (r.BaseStream.Position == r.BaseStream.Length) return;
            if (r.ReadUInt32() != PreparedHistoryFactsV1)
                throw new InvalidDataException("Unknown prepared mission history facts.");
            delivery.HistoryDay = r.ReadInt32();
            delivery.HistoryDestination = PreparedMissionBook.ReadName(r);
            if (delivery.HistoryDay < 1 || r.BaseStream.Position != r.BaseStream.Length)
                throw new InvalidDataException("Invalid prepared mission history facts.");
        }

        private void AppendPreparedHistory(ulong op, PreparedDelivery delivery, Guid actor, int currency,
            int actorAmount, int each, IReadOnlyList<Guid> recipients)
        {
            if (delivery.HistoryDay <= 0 || string.IsNullOrEmpty(delivery.HistoryDestination)) return;
            int price = delivery.Before.TotalPrice / delivery.Before.GoodCount;
            int fee = Math.Max(0, price - (actorAmount + each * recipients.Count));
            int mateFee = each == 0 ? 0 : WalletShare.Each(fee, recipients.Count + 1);
            Add(actor, actorAmount, actorAmount + fee - mateFee * recipients.Count);
            if (each > 0)
                foreach (Guid mate in recipients)
                    Add(mate, each, each + mateFee);

            void Add(Guid player, int actual, int expected)
            {
                if (!_db.Players.TryGetValue(player, out var profile)) return;
                profile.PreparedFreightHistory = PreparedHistoryWithReceipt(profile.PreparedFreightHistory, op,
                    delivery, currency, actual, expected);
            }
        }

        private static byte[] PreparedHistoryWithReceipt(byte[] prior, ulong op, PreparedDelivery delivery,
            int currency, int actual, int expected)
        {
            var book = prior != null ? PreparedMissionBook.Decode(prior) : new PreparedMissionBook();
            book.Append(new PreparedMissionBook.Receipt
            {
                Operation = op, Day = delivery.HistoryDay, Prefab = delivery.Before.GoodPrefabIndex,
                Region = currency, Expected = expected, Actual = actual, Reputation = delivery.Reputation,
                Count = 1, Destination = delivery.HistoryDestination,
            });
            return book.Encode();
        }
    }
}
