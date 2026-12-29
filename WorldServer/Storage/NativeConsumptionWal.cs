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
        private readonly Action<WorldDatabase, DurableWorldFeatures> _fence;
        private static readonly Random ElixirRandom = new Random();
        private static byte ChooseElixirRoll() { lock (ElixirRandom) return (byte)ElixirRandom.Next(1, 8); }
        internal NativeConsumptionWal(WalTransactionService tx, Func<byte> chooseElixirRoll = null, Action<WorldDatabase, DurableWorldFeatures> fence = null)
        { _fence = fence; _tx = tx; _chooseElixirRoll = chooseElixirRoll ?? ChooseElixirRoll; }
        public WalOpKind OpKind => WalOpKind.NativeConsumptionV1;

        internal bool TryCommit(Guid actor, NativeConsumptionWire.Request request, ItemRecord source,
            long utcMs, out ulong operation, out ItemRecord after, out ConsumeVitals needs, out byte[] reply)
            => TryCommit(actor, request, source, utcMs, out operation, out after, out needs, out reply, out _);

        private static bool Fail(out string target, string reason) { target = reason; return false; }

        internal bool TryCommit(Guid actor, NativeConsumptionWire.Request request, ItemRecord source,
            long utcMs, out ulong operation, out ItemRecord after, out ConsumeVitals needs, out byte[] reply,
            out string refusalReason)
        {
            operation = 0; after = null; needs = default; reply = null; refusalReason = null;
            lock (_tx.SyncRoot)
            {
                var db = _tx.Database;
                if (!db.RequiresNativeConsumption) return Fail(out refusalReason, "native-consumption-disabled");
                if ((byte)request.Kind > 2 && !db.RequiresCompleteNativeConsumption) return Fail(out refusalReason, "complete-consumption-disabled");
                if (db.WorldEpoch != request.Epoch) return Fail(out refusalReason, "epoch-mismatch");
                if (utcMs <= 0) return Fail(out refusalReason, "invalid-utc");
                if (!_tx.Database.Players.TryGetValue(actor, out var player)) return Fail(out refusalReason, "missing-player");
                if (_tx.Wal?.CanWriteDurableFeature(DurableWorldFeatures.NativeConsumptionV1) != true) return Fail(out refusalReason, "wal-feature-missing");
                if (!_tx.Database.Items.TryGetValue(request.Item, out var current) || !ReferenceEquals(current, source)) return Fail(out refusalReason, "item-instance-changed");
                if (_tx.Receipts.TryGet(actor, request.Id, utcMs, out _)) return Fail(out refusalReason, "duplicate-receipt");
                byte roll = request.Kind == NativeEatDrinkKind.Elixir && source.PrefabIndex == 98 ? _chooseElixirRoll() : (byte)0;
                if (!NativeConsumptionRules.TrySettle(request, actor, source, out var item, out var vitals, out refusalReason, roll))
                    return false;

                ulong nextOp = checked(Math.Max(_tx.Wal.LastOperationId, db.LastOperationId) + 1);
                float scheduled = db.RequiresMushroomDelivery && request.Kind == NativeEatDrinkKind.StrangeMushroom
                    ? NativeConsumptionRules.StrangeDose(source.Amount) : 0f;
                if (scheduled > 0 && !_tx.Wal.CanWriteDurableFeature(DurableWorldFeatures.StrangeMushroomDeliveryV1))
                    return Fail(out refusalReason, "mushroom-wal-feature-missing");
                var priorDose = scheduled > 0 ? db.GetRecoverableMushroom(actor, utcMs) : default;
                if (priorDose.Remaining + scheduled > NativeMushroomDose.MaxQueued)
                    return Fail(out refusalReason, "mushroom-max-queued");
                NativeMushroomDose newDose = scheduled > 0 ? NativeMushroomDose.Schedule(priorDose, nextOp, utcMs, scheduled) : default;
                byte[] original = request.Encode();
                float green = newDose.IsActive ? NativeConsumptionRules.NativeRange(player.TobaccoGreen) : 0f;
                float black = newDose.IsActive ? NativeConsumptionRules.NativeRange(player.TobaccoBlack) : 0f;
                byte[] facts = Facts(original, source, roll, newDose.IsActive, priorDose, green, black);
                if (facts.Length > MaxFactsBytes) return Fail(out refusalReason, "facts-too-large");
                item.LastTickUtcMs = utcMs;
                byte[] payload = Applied(request, item, vitals, nextOp, roll, newDose, priorDose);
                if (request.Kind == NativeEatDrinkKind.GalleySoup && !_tx.Wal.CanWriteDurableFeature(DurableWorldFeatures.GalleyPotV1))
                {
                    _fence?.Invoke(db, DurableWorldFeatures.GalleyPotV1);
                    if (!_tx.Wal.CanWriteDurableFeature(DurableWorldFeatures.GalleyPotV1)) return Fail(out refusalReason, "galley-fence-unavailable");
                }
                _tx.CommitAndReceiptLocked(OpKind, actor, request.Id, utcMs, facts, Receipt(original, payload),
                    _ => Apply(db, player, item, vitals, newDose, green, black));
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

        internal bool TryCommitProgress(Guid actor, ulong mushroomOperation, float remaining, float green, float black,
            float sleep, long utcMs, out ulong progressOperation)
        {
            progressOperation = 0;
            lock (_tx.SyncRoot)
            {
                var db = _tx.Database;
                if (!db.RequiresMushroomDelivery || actor == Guid.Empty || utcMs <= 0 ||
                    _tx.Wal?.CanWriteDurableFeature(DurableWorldFeatures.StrangeMushroomDeliveryV1) != true ||
                    !db.Players.TryGetValue(actor, out var player) ||
                    !TryProgress(db.ReadMushroomDose(actor), mushroomOperation, remaining, green, black, sleep,
                        utcMs, legacyProgress: false, out var next))
                    return false;
                byte[] facts;
                using (var stream = new MemoryStream(25))
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write((byte)7); writer.Write(mushroomOperation); writer.Write(remaining);
                    writer.Write(green); writer.Write(black); writer.Write(sleep);
                    facts = stream.ToArray();
                }
                // This is a private server fact, not a client request. Its
                // watermark advances normally but it has no idempotency receipt.
                var committed = _tx.CommitAndReceiptLocked(OpKind, actor, Guid.Empty, utcMs, facts, Array.Empty<byte>(),
                    _ => ApplyProgress(db, player, next, green, black, sleep));
                progressOperation = committed.OperationId;
                return true;
            }
        }

        private static bool TryProgress(NativeMushroomDose current, ulong operation, float remaining, float green,
            float black, float sleep, long observedUtcMs, bool legacyProgress, out NativeMushroomDose next)
        {
            next = default;
            return (!legacyProgress || current.HasBeenObserved) &&
                (!current.HasBeenObserved || remaining < current.Remaining) &&
                green >= 0f && green <= 200f && black >= 0f && black <= 200f &&
                sleep >= 0f && sleep <= 200f && current.TryProgress(operation, remaining, observedUtcMs, out next);
        }

        private static void ApplyProgress(WorldDatabase db, PlayerRecord player, NativeMushroomDose next, float green,
            float black, float sleep)
        {
            db.SetMushroomDose(player.PlayerId, next);
            player.TobaccoGreen = green; player.TobaccoBlack = black; player.Sleep = sleep;
        }

        internal static bool IsInternalProgressRecord(WalRecord record) =>
            record.OpKind == (ushort)WalOpKind.NativeConsumptionV1 &&
            record.Facts?.Length == 1 + sizeof(ulong) + 4 * sizeof(float) &&
            (record.Facts[0] == 5 || record.Facts[0] == 7) && record.Receipt?.Length == 0;

        public void ApplyReplay(WalRecord record)
        {
            var db = _tx.Database;
            if (!db.RequiresNativeConsumption || record.PlayerId == Guid.Empty || record.UtcMs <= 0 ||
                !db.Players.TryGetValue(record.PlayerId, out var player) ||
                record.Facts == null || record.Facts.Length > MaxFactsBytes ||
                record.Facts.Length == 0)
                throw Invalid();
            using (var read = new BinaryReader(new MemoryStream(record.Facts, false)))
            {
                byte version = read.ReadByte();
                if (version == 5 || version == 7)
                {
                    if (!db.RequiresMushroomDelivery || record.Facts.Length != 1 + sizeof(ulong) + 4 * sizeof(float) ||
                        record.Receipt == null || record.Receipt.Length != 0)
                        throw Invalid();
                    ulong operation = read.ReadUInt64();
                    float remaining = read.ReadSingle(), greenProgress = read.ReadSingle(), blackProgress = read.ReadSingle(), sleep = read.ReadSingle();
                    if (operation >= record.OperationId || !TryProgress(db.ReadMushroomDose(record.PlayerId), operation,
                        remaining, greenProgress, blackProgress, sleep, record.UtcMs, legacyProgress: version == 5,
                        out var next)) throw Invalid();
                    ApplyProgress(db, player, next, greenProgress, blackProgress, sleep);
                    return;
                }
                if (record.Facts.Length <= NativeConsumptionWire.IntentBytes + 1) throw Invalid();
                // v2 soup rows used a 1-byte request length; preserve their original 16-frame limit.
                int length;
                switch (version)
                {
                    case 1:
                    case 4:
                    case 6: length = NativeConsumptionWire.IntentBytes; break;
                    case 2:
                        length = read.ReadByte();
                        if (length > NativeConsumptionWire.IntentBytes + 16 * sizeof(float)) throw Invalid();
                        break;
                    case 3: case 8: length = read.ReadUInt16(); break;
                    default: throw Invalid();
                }
                if (length < NativeConsumptionWire.IntentBytes || length > NativeConsumptionWire.MaxIntentBytes)
                    throw Invalid();
                byte[] original = read.ReadBytes(length);
                if (!NativeConsumptionWire.TryRequest(original, out var request) ||
                    (request.Kind == NativeEatDrinkKind.Soup) != (version == 2 || version == 3) ||
                    (request.Kind == NativeEatDrinkKind.GalleySoup) != (version == 8) ||
                    (version == 4 || version == 6) && (!db.RequiresMushroomDelivery || request.Kind != NativeEatDrinkKind.StrangeMushroom) ||
                    ((byte)request.Kind > 2 && !db.RequiresCompleteNativeConsumption) ||
                    request.Epoch != db.WorldEpoch || request.Id != record.ClientRequestGuid ||
                    request.ObservedOperation >= record.OperationId) throw Invalid();
                var source = WorldDatabase.ReadItem(read, 7); // Stable item codec; independent of the current WST writer.
                byte roll = request.Kind == NativeEatDrinkKind.Elixir && source.PrefabIndex == 98 ? read.ReadByte() : (byte)0;
                NativeMushroomDose previous = default, newDose = default;
                float green = 0f, black = 0f;
                if (version == 4 || version == 6)
                {
                    byte hasPrevious = read.ReadByte();
                    if (hasPrevious > 1) throw Invalid();
                    if (hasPrevious != 0) previous = NativeMushroomDose.Read(read);
                    green = read.ReadSingle(); black = read.ReadSingle();
                    if (!(green >= 0f && green <= 100f && black >= 0f && black <= 100f)) throw Invalid();
                    if (previous.IsActive && (previous.Operation >= record.OperationId ||
                        !previous.RecoverAt(record.UtcMs).IsActive)) throw Invalid();
                    // A character sample can have advanced since the preceding checkpoint.
                    // Replay the exact bounded queue preimage witnessed by this commit.
                    var extant = db.GetRecoverableMushroom(record.PlayerId, record.UtcMs);
                    if (version == 6 && (extant.IsActive != previous.IsActive || extant.Remaining != previous.Remaining) ||
                        previous.IsActive && (!extant.IsActive || extant.Operation != previous.Operation ||
                            extant.RecoverUntilUtcMs != previous.RecoverUntilUtcMs || previous.Remaining > extant.Remaining))
                        throw Invalid();
                    newDose = NativeMushroomDose.Schedule(previous, record.OperationId, record.UtcMs,
                        NativeConsumptionRules.StrangeDose(source.Amount), legacyExpireAtCommit: version == 4);
                }
                if (read.BaseStream.Position != read.BaseStream.Length ||
                    (db.Items.TryGetValue(request.Item, out var prior) &&
                        (prior.Placement == ItemPlacementKind.Tombstone || prior.PrefabIndex != source.PrefabIndex ||
                         prior.ItemRevision > source.ItemRevision)) ||
                    !NativeConsumptionRules.TrySettle(request, record.PlayerId, source, out var item, out var vitals, roll))
                    throw Invalid();
                item.LastTickUtcMs = record.UtcMs;
                byte[] expect = Receipt(original, Applied(request, item, vitals, record.OperationId, roll, newDose, previous));
                if (record.Receipt == null || record.Receipt.Length != expect.Length || !StartsWith(record.Receipt, expect))
                    throw Invalid();
                if (version == 8 && (db.RequiredDurableFeatures & DurableWorldFeatures.GalleyPotV1) == 0)
                    db.Sidecars[DurableWorldLayout.FeatureSidecar] = DurableWorldLayout.Encode(db.RequiredDurableFeatures | DurableWorldFeatures.GalleyPotV1);
                Apply(db, player, item, vitals, newDose, green, black);
            }
        }

        private static InvalidDataException Invalid() => new InvalidDataException("Invalid required native consumption WAL operation.");

        private static void Apply(WorldDatabase db, PlayerRecord player, ItemRecord item, ConsumeVitals vitals, NativeMushroomDose dose, float green, float black)
        {
            // A withdrawal may only have existed after the last checkpoint.
            // Applying the exact confirmed hand/tombstone cannot leave the old
            // private slot referring to that item (including a previous holder).
            if (db.Items.TryGetValue(item.ItemId, out var older) &&
                older.Placement == ItemPlacementKind.PlayerBelt && older.HolderPlayerId != player.PlayerId &&
                db.Players.TryGetValue(older.HolderPlayerId, out var previousHolder))
                ClearBeltReference(previousHolder, item.ItemId);
            ClearBeltReference(player, item.ItemId);
            db.Items[item.ItemId] = item;
            if (dose.IsActive)
            {
                db.SetMushroomDose(player.PlayerId, dose);
                player.TobaccoGreen = green; player.TobaccoBlack = black;
            }
            // AllocateItemId also checks existing rows. Respect legacy unsigned
            // IDs but never wrap the positive native ID space in this handler.
            if (item.ItemId >= db.NextItemId)
                db.NextItemId = item.ItemId + 1;
            // These are the only fields the typed action owns.
            player.Food = vitals.Food; player.Water = vitals.Water; player.Sleep = vitals.Sleep;
            player.Protein = vitals.Protein; player.Vitamins = vitals.Vitamins; player.Alcohol = vitals.Alcohol;
        }

        private static void ClearBeltReference(PlayerRecord player, uint itemId)
        {
            if (player.BeltItemIds == null) return;
            for (int i = 0; i < player.BeltItemIds.Length; ++i)
                if (player.BeltItemIds[i] == itemId) player.BeltItemIds[i] = 0;
        }

        internal static NativeConsumptionWire.ItemProjection Project(ulong epoch, ulong operation, ItemRecord item) =>
            new NativeConsumptionWire.ItemProjection(epoch, operation, item.ItemId, item.ItemRevision,
                item.PrefabIndex, item.Amount, item.Health, item.Placement == ItemPlacementKind.Tombstone,
                NativeSoupSlice.IsPot(item.PrefabIndex) ? (float[])item.ExtraValues.Clone() : null);

        private static byte[] Applied(NativeConsumptionWire.Request req, ItemRecord item, ConsumeVitals vitals, ulong op, byte roll,
            NativeMushroomDose dose, NativeMushroomDose prior) =>
            NativeConsumptionWire.EncodeResult(req, NativeConsumptionWire.Outcome.Applied, Project(req.Epoch, op, item),
                vitals, roll, dose.IsActive ? (byte)(prior.IsActive ? 1 : 2) : (byte)0).Payload;

        private static byte[] Facts(byte[] request, ItemRecord item, byte roll, bool durableMushroom, NativeMushroomDose prior, float green, float black)
        {
            using (var stream = new MemoryStream(256))
            using (var writer = new BinaryWriter(stream))
            {
                if (request[0] == (byte)NativeEatDrinkKind.Soup || request[0] == (byte)NativeEatDrinkKind.GalleySoup) { writer.Write(request[0] == (byte)NativeEatDrinkKind.Soup ? (byte)3 : (byte)8); writer.Write(checked((ushort)request.Length)); }
                else writer.Write((byte)(durableMushroom ? 6 : 1));
                writer.Write(request);
                WorldDatabase.WriteItem(writer, item, 7);
                if (roll != 0) writer.Write(roll);
                if (durableMushroom)
                {
                    writer.Write((byte)(prior.IsActive ? 1 : 0));
                    if (prior.IsActive) prior.Write(writer);
                    writer.Write(green); writer.Write(black);
                }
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
