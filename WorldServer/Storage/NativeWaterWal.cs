using System;
using System.IO;
using SailwindCoop.Net;
using static SailwindCoop.Net.NativeWaterProjection;

namespace SailwindCoop.WorldServer
{
    // One WAL fact contains both validated custody preimages. They can be
    // newer than the checkpoint (e.g. pickup, drop or creation before a pour).
    // Only the water scalar and revision are changed by the operation.
    internal sealed class NativeWaterWal : IWalRecordHandler
    {
        private const int MaxFactsBytes = 4096;
        private const int CommitBytes = 82;
        private readonly WalTransactionService _tx;
        internal NativeWaterWal(WalTransactionService tx) => _tx = tx;
        public WalOpKind OpKind => WalOpKind.NativeWaterV1;

        // Vanilla Steam 27491577 component data, not CLR defaults.
        internal static float Capacity(int prefab) =>
            prefab == 156 ? 10f : prefab == 157 ? 20f : prefab >= 382 && prefab <= 384 ? 5f : 0f;

        internal static bool Bottle(int prefab) => prefab >= 10 && prefab <= 13 || prefab == 40 ||
            prefab >= 55 && prefab <= 58 || prefab == 70 || prefab >= 100 && prefab <= 103 || prefab == 206 || prefab == 228;

        private static bool Public(ItemRecord item) => item.Placement == ItemPlacementKind.WorldShore ||
            item.Placement == ItemPlacementKind.VesselDeck || item.Placement == ItemPlacementKind.PlayerHand;

        internal static bool CanUse(Guid actor, ItemRecord source, ItemRecord target)
        {
            if (actor == Guid.Empty || source == null || target == null || source.UnpaidPurchase || target.UnpaidPurchase ||
                !Bottle(source.PrefabIndex) || Capacity(target.PrefabIndex) == 0f || !source.IsSold || !target.IsSold ||
                source.Amount != 1f || !Public(source) || !Public(target))
                return false;
            if (source.Placement == ItemPlacementKind.PlayerHand && source.HolderPlayerId == actor) return true;
            return target.PrefabIndex <= 157 && target.Placement == ItemPlacementKind.PlayerHand &&
                target.HolderPlayerId == actor && source.MissionIndex < 0;
        }

        private static Endpoint Before(ItemRecord item) =>
            new Endpoint(item.ItemId, item.PrefabIndex, item.ItemRevision, item.Health);

        private static bool Matches(Commit commit, Guid actor, ItemRecord source, ItemRecord target, ulong world) =>
            commit.Intent.Authority.World == world && CanUse(actor, source, target) &&
            (target.PrefabIndex >= 382) == commit.Intent.Heat.HasValue &&
            TryCommit(commit.Intent, commit.Intent.Authority, Before(source), Before(target),
                Capacity(target.PrefabIndex), false, out var validated) &&
            validated.Source.Matches(commit.Source) && validated.Target.Matches(commit.Target) && validated.Heat == commit.Heat;

        internal bool TryWrite(Guid actor, Commit commit, ItemRecord source, ItemRecord target, long utcMs, out ulong operation)
        {
            operation = 0;
            lock (_tx.SyncRoot)
            {
                var db = _tx.Database;
                if (!db.RequiresNativeWater || _tx.Wal?.CanWriteDurableFeature(DurableWorldFeatures.NativeWaterV1) != true ||
                    utcMs <= 0 || !db.Players.ContainsKey(actor) || !Matches(commit, actor, source, target, db.WorldEpoch) ||
                    !db.Items.TryGetValue(source.ItemId, out var from) || !ReferenceEquals(from, source) ||
                    !db.Items.TryGetValue(target.ItemId, out var to) || !ReferenceEquals(to, target))
                    return false;
                byte[] facts = Facts(commit, source, target);
                if (facts.Length > MaxFactsBytes) return false;
                // The run-local request id cannot deduplicate a new action after
                // restart. Record the canonical pair, not a persistent client receipt.
                var record = new WalRecord
                {
                    OperationId = checked(Math.Max(_tx.Wal.LastOperationId, db.LastOperationId) + 1),
                    OpKind = (ushort)OpKind,
                    PlayerId = actor,
                    UtcMs = utcMs,
                    Facts = facts,
                    Receipt = Array.Empty<byte>(),
                };
                _tx.Wal.AppendAndApply(record, op =>
                {
                    ApplyVolumes(commit, source, target);
                    _tx.AdvanceOpLocked(op);
                });
                operation = record.OperationId;
                return true;
            }
        }

        public void ApplyReplay(WalRecord record)
        {
            var db = _tx.Database;
            if (!db.RequiresNativeWater || record.UtcMs <= 0 || record.ClientRequestGuid != Guid.Empty ||
                (record.Receipt?.Length ?? 0) != 0 || !db.Players.ContainsKey(record.PlayerId) ||
                record.Facts == null || record.Facts.Length > MaxFactsBytes || record.Facts.Length <= CommitBytes + 1)
                throw Invalid();
            using (var read = new BinaryReader(new MemoryStream(record.Facts, false)))
            {
                if (read.ReadByte() != 1) throw Invalid();
                var wire = new WorldAdminEnvelopeMsg
                {
                    SubType = NativeWaterCommitWire.CommitSubtype,
                    Payload = read.ReadBytes(CommitBytes),
                };
                if (!NativeWaterCommitWire.TryCommit(wire, out var commit)) throw Invalid();
                var source = WorldDatabase.ReadItem(read, 7);
                var target = WorldDatabase.ReadItem(read, 7);
                if (read.BaseStream.Position != read.BaseStream.Length ||
                    !Matches(commit, record.PlayerId, source, target, db.WorldEpoch) ||
                    !CanReplay(db, source) || !CanReplay(db, target))
                    throw Invalid();

                ApplyVolumes(commit, source, target);
                ReplayPublicItem(db, source);
                ReplayPublicItem(db, target);
                uint maxId = Math.Max(source.ItemId, target.ItemId);
                if (maxId >= db.NextItemId) db.NextItemId = maxId + 1;
            }
        }

        private static void ReplayPublicItem(WorldDatabase db, ItemRecord item)
        {
            // A withdrawal may have happened between the saved belt slot
            // and the accepted pour. Don't leave a phantom private reference.
            if (db.Items.TryGetValue(item.ItemId, out var older) && older.Placement == ItemPlacementKind.PlayerBelt &&
                db.Players.TryGetValue(older.HolderPlayerId, out var player) && player.BeltItemIds != null)
                for (int i = 0; i < player.BeltItemIds.Length; ++i)
                    if (player.BeltItemIds[i] == item.ItemId) player.BeltItemIds[i] = 0;
            db.Items[item.ItemId] = item;
        }

        private static bool CanReplay(WorldDatabase db, ItemRecord item) =>
            item.ItemId <= int.MaxValue &&
            (!db.Items.TryGetValue(item.ItemId, out var prior) ||
                (prior.Placement != ItemPlacementKind.Tombstone && prior.PrefabIndex == item.PrefabIndex &&
                 prior.ItemRevision <= item.ItemRevision && prior.LifecycleRevision <= item.LifecycleRevision));

        private static InvalidDataException Invalid() => new InvalidDataException("Invalid required native water WAL operation.");

        // Kettle temperature is transient in the native save layout. It remains in the
        // wire echo but is deliberately not introduced as a persistent item field here.
        internal static void ApplyVolumes(Commit commit, ItemRecord source, ItemRecord target)
        {
            source.Health = commit.Source.Water;
            target.Health = commit.Target.Water;
            source.ItemRevision = commit.Source.Revision;
            target.ItemRevision = commit.Target.Revision;
        }

        private static byte[] Facts(Commit commit, ItemRecord source, ItemRecord target)
        {
            using (var stream = new MemoryStream(512))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write((byte)1);
                writer.Write(NativeWaterCommitWire.Pack(commit).Payload);
                WorldDatabase.WriteItem(writer, source, 7);
                WorldDatabase.WriteItem(writer, target, 7);
                return stream.ToArray();
            }
        }
    }
}
