using System;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // One absolute accepted observation, not a series of client deltas.
    // No user receipt slot is consumed by this continuous background stream.
    internal sealed class PairedMarketWal : IWalRecordHandler
    {
        private const byte Version = 1;
        private const int MaxMarketRecord = 2 * 1024 * 1024 + 196608 + 64 * 1024 + 128;
        private readonly WalTransactionService _tx;
        internal PairedMarketWal(WalTransactionService tx) => _tx = tx;
        public WalOpKind OpKind => WalOpKind.PairedEconomyMarket;
        private WorldDatabase Db => _tx.Database;

        internal void Commit(byte[] snapshot)
        {
            lock (_tx.SyncRoot)
            {
                if (_tx.IsReadOnly || _tx.Wal == null) throw new IOException("Paired market WAL is unavailable.");
                if (snapshot == null || snapshot.Length > MaxMarketRecord ||
                    !ValidClock(Db.GameDay, Db.TimeOfDay))
                    throw new InvalidDataException("Paired market record exceeds bounds.");
                using var buffer = new MemoryStream();
                using var writer = new BinaryWriter(buffer);
                writer.Write(Version); writer.Write(Db.WorldEpoch); writer.Write(Db.GameDay); writer.Write(Db.TimeOfDay);
                writer.Write(snapshot);
                writer.Flush();
                _tx.Wal.AppendAndApply(new WalRecord
                {
                    OperationId = checked(Math.Max(Db.LastOperationId, _tx.Wal.LastOperationId) + 1),
                    OpKind = (ushort)OpKind,
                    UtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Facts = buffer.ToArray(),
                }, op =>
                {
                    Db.Sidecars[ServerModCompatCoordinator.SidecarMarket] = snapshot;
                    _tx.AdvanceOpLocked(op);
                });
            }
        }

        public void ApplyReplay(WalRecord record)
        {
            if (record.Facts == null || record.Facts.Length <= 17 || record.Facts.Length > MaxMarketRecord + 17 ||
                record.PlayerId != Guid.Empty || record.ClientRequestGuid != Guid.Empty || (record.Receipt?.Length ?? 0) != 0)
                throw new InvalidDataException("Invalid paired market WAL record.");
            using var r = new BinaryReader(new MemoryStream(record.Facts, writable: false));
            if (r.ReadByte() != Version || r.ReadUInt64() != Db.WorldEpoch)
                throw new InvalidDataException("Paired market WAL belongs to another world or version.");
            int day = r.ReadInt32();
            float hours = r.ReadSingle();
            byte[] snapshot = r.ReadBytes(record.Facts.Length - 17);
            if (!ValidClock(day, hours) || !ServerModCompatCoordinator.VerifyPairedMarketRecord(snapshot, day))
                throw new InvalidDataException("Incomplete native market and fleet WAL record.");
            // The previous checkpoint can predate the observed FX day.
            // Advance the clock only, preserving newer checkpoint calendar data.
            if (day > Db.GameDay)
            {
                int previous = Db.GameDay;
                Db.GameDay = day;
                Db.TimeOfDay = hours;
                foreach (var item in Db.Items.Values)
                    if (WorldServerHost.CargoCarrierIndex(item) >= 0)
                        CargoStorageCalendar.AdvanceAge(item, previous, day);
            }
            else if (day == Db.GameDay && hours > Db.TimeOfDay) Db.TimeOfDay = hours;
            Db.Sidecars[ServerModCompatCoordinator.SidecarMarket] = snapshot;
        }

        private static bool ValidClock(int day, float hours) => day >= 1 && day < int.MaxValue && hours >= 0f && hours < 24f;
    }
}
