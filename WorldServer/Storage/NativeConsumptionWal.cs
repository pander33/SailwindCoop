using System;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Atomicity boundary: the ordinary pre-action sample does not contain an
    // effect. Only this record may publish both the item and its owner's delta.
    // Carry a validated item preimage so a post-checkpoint pickup/created item
    // does not prevent recovering the exact committed item and needs together.
    internal sealed class NativeConsumptionWal : IWalRecordHandler
    {
        private const int MaxFactsBytes = 2048;
        private readonly WalTransactionService _tx;
        private readonly Func<byte> _chooseElixirRoll;
        private static readonly Random ElixirRandom = new Random();
        private static byte ChooseElixirRoll() { lock (ElixirRandom) return (byte)ElixirRandom.Next(1, 8); }
        internal NativeConsumptionWal(WalTransactionService tx, Func<byte> chooseElixirRoll = null)
        { _tx = tx; _chooseElixirRoll = chooseElixirRoll ?? ChooseElixirRoll; }
        public WalOpKind OpKind => WalOpKind.NativeConsumptionV1;

        internal bool TryCommit(Guid actor, NativeConsumptionWire.Request request, ItemRecord source,
            long utcMs, out ulong operation, out ItemRecord after, out ConsumeVitals needs, out byte[] reply)
        {
            operation = 0; after = null; needs = default; reply = null;
            lock (_tx.SyncRoot)
            {
                var db = _tx.Database;
                if (!db.RequiresNativeConsumption || (byte)request.Kind > 2 && !db.RequiresCompleteNativeConsumption || db.WorldEpoch != request.Epoch || utcMs <= 0 ||
                    !_tx.Database.Players.TryGetValue(actor, out var player) ||
                    _tx.Wal?.CanWriteDurableFeature(DurableWorldFeatures.NativeConsumptionV1) != true ||
                    !_tx.Database.Items.TryGetValue(request.Item, out var current) || !ReferenceEquals(current, source) ||
                    _tx.Receipts.TryGet(actor, request.Id, utcMs, out _))
                    return false;
                byte roll = request.Kind == NativeEatDrinkKind.Elixir && source.PrefabIndex == 98 ? _chooseElixirRoll() : (byte)0;
                if (!NativeConsumptionRules.TrySettle(request, actor, source, out var item, out var vitals, roll))
                    return false;

                byte[] original = request.Encode();
                byte[] facts = Facts(original, source, roll);
                if (facts.Length > MaxFactsBytes) return false;
                item.LastTickUtcMs = utcMs;
                ulong nextOp = checked(Math.Max(_tx.Wal.LastOperationId, db.LastOperationId) + 1);
                byte[] payload = Applied(request, item, vitals, nextOp, roll);
                _tx.CommitAndReceiptLocked(OpKind, actor, request.Id, utcMs, facts, Receipt(original, payload),
                    _ => Apply(db, player, item, vitals));
                operation = nextOp; after = item; needs = vitals; reply = payload;
                return true;
            }
        }

        internal static bool TryRecall(OperationReceiptRecord existing, NativeConsumptionWire.Request request, out byte[] reply)
        {
            reply = null;
            var raw = existing.ResultPayload;
            if (existing.OpKind != (ushort)WalOpKind.NativeConsumptionV1 ||
                raw == null || raw.Length <= NativeConsumptionWire.IntentBytes ||
                !StartsWith(raw, request.Encode())) return false;
            int prefix = request.Encode().Length;
            reply = new byte[raw.Length - prefix];
            Buffer.BlockCopy(raw, prefix, reply, 0, reply.Length);
            return NativeConsumptionWire.TryResult(reply, out var id, out var session, out var outcome, out var item, out _) &&
                outcome == NativeConsumptionWire.Outcome.Applied && id == request.Id && session == request.Session &&
                item.Epoch == request.Epoch && item.Operation == existing.OperationId;
        }

        public void ApplyReplay(WalRecord record)
        {
            var db = _tx.Database;
            if (!db.RequiresNativeConsumption || record.PlayerId == Guid.Empty || record.UtcMs <= 0 ||
                !db.Players.TryGetValue(record.PlayerId, out var player) ||
                record.Facts == null || record.Facts.Length > MaxFactsBytes ||
                record.Facts.Length <= NativeConsumptionWire.IntentBytes + 1)
                throw Invalid();
            using (var read = new BinaryReader(new MemoryStream(record.Facts, false)))
            {
                byte version = read.ReadByte();
                // v2 soup rows used a 1-byte request length; preserve their original 16-frame limit.
                int length;
                switch (version)
                {
                    case 1: length = NativeConsumptionWire.IntentBytes; break;
                    case 2:
                        length = read.ReadByte();
                        if (length > NativeConsumptionWire.IntentBytes + 16 * sizeof(float)) throw Invalid();
                        break;
                    case 3: length = read.ReadUInt16(); break;
                    default: throw Invalid();
                }
                if (length < NativeConsumptionWire.IntentBytes || length > NativeConsumptionWire.MaxIntentBytes)
                    throw Invalid();
                byte[] original = read.ReadBytes(length);
                if (!NativeConsumptionWire.TryRequest(original, out var request) ||
                    (request.Kind == NativeEatDrinkKind.Soup) != (version >= 2) ||
                    ((byte)request.Kind > 2 && !db.RequiresCompleteNativeConsumption) ||
                    request.Epoch != db.WorldEpoch || request.Id != record.ClientRequestGuid ||
                    request.ObservedOperation >= record.OperationId) throw Invalid();
                var source = WorldDatabase.ReadItem(read, 7); // Stable item codec; independent of the current WST writer.
                byte roll = request.Kind == NativeEatDrinkKind.Elixir && source.PrefabIndex == 98 ? read.ReadByte() : (byte)0;
                if (read.BaseStream.Position != read.BaseStream.Length ||
                    (db.Items.TryGetValue(request.Item, out var prior) &&
                        (prior.Placement == ItemPlacementKind.Tombstone || prior.PrefabIndex != source.PrefabIndex ||
                         prior.ItemRevision > source.ItemRevision)) ||
                    !NativeConsumptionRules.TrySettle(request, record.PlayerId, source, out var item, out var vitals, roll))
                    throw Invalid();
                item.LastTickUtcMs = record.UtcMs;
                byte[] expect = Receipt(original, Applied(request, item, vitals, record.OperationId, roll));
                if (record.Receipt == null || record.Receipt.Length != expect.Length || !StartsWith(record.Receipt, expect))
                    throw Invalid();
                Apply(db, player, item, vitals);
            }
        }

        private static InvalidDataException Invalid() => new InvalidDataException("Invalid required native consumption WAL operation.");

        private static void Apply(WorldDatabase db, PlayerRecord player, ItemRecord item, ConsumeVitals vitals)
        {
            db.Items[item.ItemId] = item;
            // AllocateItemId also checks existing rows. Respect legacy unsigned
            // IDs but never wrap the positive native ID space in this handler.
            if (item.ItemId >= db.NextItemId)
                db.NextItemId = item.ItemId + 1;
            // These are the only fields the typed action owns.
            player.Food = vitals.Food; player.Water = vitals.Water; player.Sleep = vitals.Sleep;
            player.Protein = vitals.Protein; player.Vitamins = vitals.Vitamins; player.Alcohol = vitals.Alcohol;
        }

        internal static NativeConsumptionWire.ItemProjection Project(ulong epoch, ulong operation, ItemRecord item) =>
            new NativeConsumptionWire.ItemProjection(epoch, operation, item.ItemId, item.ItemRevision,
                item.PrefabIndex, item.Amount, item.Health, item.Placement == ItemPlacementKind.Tombstone,
                NativeSoupSlice.IsPot(item.PrefabIndex) ? (float[])item.ExtraValues.Clone() : null);

        private static byte[] Applied(NativeConsumptionWire.Request req, ItemRecord item, ConsumeVitals vitals, ulong op, byte roll) =>
            NativeConsumptionWire.EncodeResult(req, NativeConsumptionWire.Outcome.Applied, Project(req.Epoch, op, item), vitals, roll).Payload;

        private static byte[] Facts(byte[] request, ItemRecord item, byte roll)
        {
            using (var stream = new MemoryStream(256))
            using (var writer = new BinaryWriter(stream))
            {
                if (request[0] == (byte)NativeEatDrinkKind.Soup) { writer.Write((byte)3); writer.Write(checked((ushort)request.Length)); }
                else writer.Write((byte)1);
                writer.Write(request);
                WorldDatabase.WriteItem(writer, item, 7);
                if (roll != 0) writer.Write(roll);
                return stream.ToArray();
            }
        }

        private static byte[] Receipt(byte[] request, byte[] result)
        {
            var all = new byte[request.Length + result.Length];
            Buffer.BlockCopy(request, 0, all, 0, request.Length);
            Buffer.BlockCopy(result, 0, all, request.Length, result.Length);
            return all;
        }

        private static bool StartsWith(byte[] actual, byte[] prefix)
        {
            if (actual == null || actual.Length < prefix.Length) return false;
            for (int i = 0; i < prefix.Length; ++i) if (actual[i] != prefix[i]) return false;
            return true;
        }
    }
}
