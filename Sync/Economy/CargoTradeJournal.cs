using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    internal sealed class CargoTradeJournal
    {
        private const string Prefix = "SailwindCoop.CargoTrade.";
        private const string ReviewPrefix = "SailwindCoop.CargoTradeReview.";
        internal readonly List<TradePurchaseMsg> Pending = new List<TradePurchaseMsg>();
        internal readonly List<TradePurchaseMsg> NeedsReconciliation = new List<TradePurchaseMsg>();

        internal void LoadProfile(Dictionary<string, string> data, Guid? onlyWorld = null)
        {
            Pending.Clear();
            NeedsReconciliation.Clear();
            if (data == null) return;
            foreach (var entry in data.Where(entry => entry.Key.StartsWith(Prefix, StringComparison.Ordinal) ||
                                                    entry.Key.StartsWith(ReviewPrefix, StringComparison.Ordinal))
                .OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                byte[] bytes = Convert.FromBase64String(entry.Value);
                if (onlyWorld.HasValue && (bytes.Length < 17 || TradeSaleMsg.ReadId(new NetDataReader(bytes, 1, bytes.Length)) != onlyWorld.Value))
                    continue;
                var reader = new NetDataReader(bytes);
                if (reader.GetByte() != (byte)MsgType.TradePurchase) throw new FormatException("Invalid pending cargo trade");
                var batch = new TradePurchaseMsg();
                batch.Read(reader, profile: true);
                if (reader.AvailableBytes != 0) throw new FormatException("Invalid pending cargo trade length");
                (entry.Key.StartsWith(ReviewPrefix, StringComparison.Ordinal) ? NeedsReconciliation : Pending).Add(batch);
            }
        }

        internal void SaveProfile(Dictionary<string, string> data)
        {
            SaveBatches(data, Prefix, Pending);
            SaveBatches(data, ReviewPrefix, NeedsReconciliation);
        }

        private static void SaveBatches(Dictionary<string, string> data, string prefix, List<TradePurchaseMsg> batches)
        {
            for (int i = 0; i < batches.Count; i++)
            {
                var writer = Protocol.Write(batches[i]);
                writer.Put(batches[i].PersonalWalletUnknown);
                data[prefix + i.ToString("D8", CultureInfo.InvariantCulture)] = Convert.ToBase64String(writer.CopyData());
            }
        }
    }
}
