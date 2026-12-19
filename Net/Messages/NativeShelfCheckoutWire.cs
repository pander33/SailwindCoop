using System;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // Private intents/receipts and an absolute public stock revision. A quote
    // and a status lookup never create a financial operation.
    internal static class NativeShelfCheckoutWire
    {
        internal const uint QuoteRevision = uint.MaxValue;
        internal const uint StatusRevision = uint.MaxValue - 1;
        internal const int PreparedQuoteLeaseSeconds = 15;
        internal const ModFeatures ConflictingMods =
            ModFeatures.EconomyOverhaul | ModFeatures.BetterTradeBook | ModFeatures.SharedMarkets;
        private const uint ProjectionTag = 0x3150534eu; // NSP1
        private const uint ArchivedStatusTag = 0x3141534eu; // NSA1
        private const int ArchivedStatusBytes = 6;
        private const int IntentBytes = 30, ProjectionBytes = 38, StockBytes = 22;
        private const int ReceiptHeaderBytes = 33, MaxReceiptPayload = 256;

        internal readonly struct Intent
        {
            internal readonly Guid Id;
            internal readonly ushort Site;
            internal readonly uint Bubble, Epoch, ExpectedRevision;
            internal Intent(Guid id, ushort site, uint bubble, uint epoch, uint expectedRevision)
            { Id = id; Site = site; Bubble = bubble; Epoch = epoch; ExpectedRevision = expectedRevision; }
        }

        internal readonly struct Projection
        {
            internal readonly ushort Site;
            internal readonly uint ItemId, Revision;
            internal readonly int PrefabIndex, Currency, Debit, Balance;
            internal readonly long RestockUnixMs;
            internal Projection(ushort site, uint itemId, int prefabIndex, int currency,
                int debit, int balance, uint revision, long restockUnixMs)
            {
                Site = site; ItemId = itemId; PrefabIndex = prefabIndex; Currency = currency;
                Debit = debit; Balance = balance; Revision = revision; RestockUnixMs = restockUnixMs;
            }
        }

        internal readonly struct Stock
        {
            internal readonly ushort Site;
            internal readonly uint Revision;
            internal readonly long RestockUnixMs, ServerUnixMs;
            internal Stock(ushort site, uint revision, long restockUnixMs, long serverUnixMs)
            { Site = site; Revision = revision; RestockUnixMs = restockUnixMs; ServerUnixMs = serverUnixMs; }
        }

        internal static bool HasConflictingMods(ModCapabilityEntry[] capabilities)
        {
            foreach (var cap in capabilities ?? Array.Empty<ModCapabilityEntry>())
                if (cap != null && (ModCapabilityMap.ClampClientFlags(cap.Guid, cap.FeatureFlags) & ConflictingMods) != 0)
                    return true;
            return false;
        }

        internal static bool ValidTerms(int prefab, int currency, int debit) =>
            prefab > 0 && prefab < 390 && currency >= 0 && currency < 4 && debit > 0;

        internal static WorldAdminEnvelopeMsg EncodeIntent(Intent value)
        {
            var w = new NetDataWriter();
            BubbleWire.PutGuid(w, value.Id);
            w.Put(value.Site); w.Put(value.Bubble); w.Put(value.Epoch); w.Put(value.ExpectedRevision);
            return Pack(WorldAdminSubType.NativeShelfCheckoutIntentV1, w);
        }

        internal static bool TryIntent(WorldAdminEnvelopeMsg msg, out Intent value)
        {
            value = default;
            if (msg?.SubType != (ushort)WorldAdminSubType.NativeShelfCheckoutIntentV1 ||
                msg.Payload?.Length != IntentBytes) return false;
            var r = new NetDataReader(msg.Payload);
            var id = BubbleWire.ReadGuid(r);
            ushort site = r.GetUShort();
            uint bubble = r.GetUInt(), epoch = r.GetUInt(), revision = r.GetUInt();
            if (id == Guid.Empty || site == 0 || (revision != StatusRevision && (bubble == 0 || epoch == 0)))
                return false;
            value = new Intent(id, site, bubble, epoch, revision);
            return true;
        }

        internal static byte[] EncodeProjection(Projection value)
        {
            var w = new NetDataWriter();
            w.Put(ProjectionTag); w.Put(value.Site); w.Put(value.ItemId);
            w.Put(value.PrefabIndex); w.Put(value.Currency); w.Put(value.Debit); w.Put(value.Balance);
            w.Put(value.Revision); w.Put(value.RestockUnixMs);
            return w.CopyData();
        }

        internal static bool TryProjection(byte[] payload, out Projection value)
        {
            value = default;
            if (payload?.Length != ProjectionBytes) return false;
            var r = new NetDataReader(payload);
            if (r.GetUInt() != ProjectionTag) return false;
            ushort site = r.GetUShort(); uint item = r.GetUInt();
            int prefab = r.GetInt(), currency = r.GetInt(), debit = r.GetInt(), balance = r.GetInt();
            uint revision = r.GetUInt(); long restock = r.GetLong();
            if (site == 0 || !ValidTerms(prefab, currency, debit) || balance < 0 || item > int.MaxValue ||
                revision >= StatusRevision || restock < 0 || (revision == 0) != (restock == 0) ||
                (item != 0 && revision == 0)) return false;
            value = new Projection(site, item, prefab, currency, debit, balance, revision, restock);
            return true;
        }

        // A no-receipt outcome can be irrevocable without proving whether a
        // debit happened in the past. It uses the existing Conflict envelope:
        // older clients keep their ticket instead of mistaking this for Rejected.
        internal static OperationReceiptMsg ArchivedStatus(Intent intent) =>
            new OperationReceiptMsg
            {
                ClientRequestGuid = intent.Id,
                Status = (byte)OperationReceiptStatus.Conflict,
                ResultPayload = ArchivedStatusPayload(intent.Site),
            };

        private static byte[] ArchivedStatusPayload(ushort site)
        {
            var w = new NetDataWriter();
            w.Put(ArchivedStatusTag);
            w.Put(site);
            return w.CopyData();
        }

        internal static bool IsArchivedStatus(OperationReceiptMsg receipt, Guid pendingId, ushort pendingSite)
        {
            if (pendingId == Guid.Empty || pendingSite == 0 || receipt?.ClientRequestGuid != pendingId ||
                receipt.Status != (byte)OperationReceiptStatus.Conflict || receipt.OperationId != 0 ||
                receipt.ResultPayload?.Length != ArchivedStatusBytes)
                return false;
            var r = new NetDataReader(receipt.ResultPayload);
            return r.GetUInt() == ArchivedStatusTag && r.GetUShort() == pendingSite;
        }

        internal static WorldAdminEnvelopeMsg EncodeResult(OperationReceiptMsg value)
        {
            if (!ValidReceipt(value)) throw new ArgumentException("Invalid shelf receipt.", nameof(value));
            var w = new NetDataWriter();
            value.Serialize(w);
            return Pack(WorldAdminSubType.NativeShelfCheckoutResultV1, w);
        }

        internal static bool TryResult(WorldAdminEnvelopeMsg msg, out OperationReceiptMsg value)
        {
            value = null;
            if (msg?.SubType != (ushort)WorldAdminSubType.NativeShelfCheckoutResultV1 ||
                msg.Payload == null || msg.Payload.Length < ReceiptHeaderBytes ||
                msg.Payload.Length > ReceiptHeaderBytes + MaxReceiptPayload) return false;
            try
            {
                var r = new NetDataReader(msg.Payload);
                var candidate = new OperationReceiptMsg();
                candidate.Deserialize(r);
                if (r.AvailableBytes != 0 || !ValidReceipt(candidate)) return false;
                value = candidate;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool ValidReceipt(OperationReceiptMsg receipt)
        {
            if (receipt == null || receipt.ClientRequestGuid == Guid.Empty ||
                receipt.Status > (byte)OperationReceiptStatus.Conflict ||
                (receipt.ResultPayload?.Length ?? 0) > MaxReceiptPayload)
                return false;

            if (receipt.Status == (byte)OperationReceiptStatus.Rejected ||
                receipt.Status == (byte)OperationReceiptStatus.Conflict) return receipt.OperationId == 0;

            return TryProjection(receipt.ResultPayload, out var projection) &&
                (receipt.OperationId == 0) == (projection.ItemId == 0) &&
                (receipt.OperationId != 0 || receipt.Status == (byte)OperationReceiptStatus.Applied);
        }

        internal static WorldAdminEnvelopeMsg EncodeStock(Stock value)
        {
            var w = new NetDataWriter();
            w.Put(value.Site); w.Put(value.Revision); w.Put(value.RestockUnixMs); w.Put(value.ServerUnixMs);
            return Pack(WorldAdminSubType.NativeShelfCheckoutStockV1, w);
        }

        internal static bool TryStock(WorldAdminEnvelopeMsg msg, out Stock value)
        {
            value = default;
            if (msg?.SubType != (ushort)WorldAdminSubType.NativeShelfCheckoutStockV1 ||
                msg.Payload?.Length != StockBytes) return false;
            var r = new NetDataReader(msg.Payload);
            ushort site = r.GetUShort(); uint revision = r.GetUInt(); long restock = r.GetLong(), serverNow = r.GetLong();
            if (site == 0 || revision >= StatusRevision || restock < 0 || serverNow <= 0 ||
                (revision == 0) != (restock == 0)) return false;
            value = new Stock(site, revision, restock, serverNow);
            return true;
        }

        private static WorldAdminEnvelopeMsg Pack(WorldAdminSubType type, NetDataWriter writer) =>
            new WorldAdminEnvelopeMsg { SubType = (ushort)type, Payload = writer.CopyData() };
    }
}
