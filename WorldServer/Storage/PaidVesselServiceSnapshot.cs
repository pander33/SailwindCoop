using System;
using System.Collections.Generic;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // Bounded, required WST8 trailer. No lease, retry counter, client revision
    // or paid balance is duplicated here. One recorded service per vessel;
    // original prices and outcomes still belong to their WAL receipts.
    internal static class PaidVesselServiceSnapshot
    {
        private const uint Magic = 0x31535650u; // PVS1
        private const int HeaderBytes = 2 * sizeof(int), RowBytes = 16 + sizeof(ulong) + sizeof(uint);
        private const int MaxVessels = ushort.MaxValue - 1;

        private static bool NamesVessel(WorldDatabase db, VesselRecord vessel) =>
            vessel != null && vessel.VesselId != Guid.Empty && vessel.BoatIndex != 0 && vessel.BoatIndex != ushort.MaxValue &&
            db.Vessels.TryGetValue(vessel.VesselId, out var current) && ReferenceEquals(vessel, current) &&
            db.VesselByBoatIndex.TryGetValue(vessel.BoatIndex, out var indexed) && indexed == vessel.VesselId;

        private static bool Valid(WorldDatabase db, VesselRecord vessel, ulong operation, uint paidGeneration) =>
            NamesVessel(db, vessel) && paidGeneration > 1 && paidGeneration <= vessel.Generation &&
            operation != 0 && operation <= db.LastOperationId;

        internal static bool CanRecord(WorldDatabase db, VesselRecord vessel) =>
            db.RequiresPaidVesselService && db.WorldEpoch != 0 && NamesVessel(db, vessel) &&
            vessel.Generation > 0 && vessel.Generation < uint.MaxValue && !vessel.IsStored &&
            ((vessel.LastPaidServiceOp == 0 && vessel.LastPaidServiceGeneration == 0) ||
             Valid(db, vessel, vessel.LastPaidServiceOp, vessel.LastPaidServiceGeneration));

        // Recovery, admin moves and structural changes can advance Generation
        // without purchasing anything. Derive a witness for the current body
        // from the same vessel, never rewrite the paid outcome's generation.
        internal static bool TryCurrentMarker(WorldDatabase db, Guid vesselId, out PaidVesselServiceMarker marker)
        {
            marker = default;
            if (!db.RequiresPaidVesselService || db.WorldEpoch == 0 || !db.Vessels.TryGetValue(vesselId, out var vessel) ||
                vessel == null || vessel.VesselId != vesselId || vessel.IsStored ||
                !Valid(db, vessel, vessel.LastPaidServiceOp, vessel.LastPaidServiceGeneration))
                return false;

            // The operation ID is also the initial monotonic materialization
            // revision. Body cuts use actual current data, not the receipt.
            marker = new PaidVesselServiceMarker(vesselId, db.WorldEpoch, vessel.Generation,
                vessel.LastPaidServiceOp, vessel.LastPaidServiceOp);
            return true;
        }

        internal static void Write(BinaryWriter writer, WorldDatabase db)
        {
            var rows = new List<VesselRecord>();
            var operations = new HashSet<ulong>();
            foreach (var entry in db.Vessels)
            {
                var vessel = entry.Value;
                if (vessel.LastPaidServiceOp == 0 && vessel.LastPaidServiceGeneration == 0) continue;
                if (rows.Count >= MaxVessels || entry.Key != vessel.VesselId || !operations.Add(vessel.LastPaidServiceOp) ||
                    !Valid(db, vessel, vessel.LastPaidServiceOp, vessel.LastPaidServiceGeneration))
                    throw new InvalidDataException("Invalid paid vessel service checkpoint.");
                rows.Add(vessel);
            }
            rows.Sort((a, b) => a.VesselId.CompareTo(b.VesselId));
            writer.Write(Magic);
            writer.Write(rows.Count);
            foreach (var row in rows)
            {
                writer.Write(row.VesselId.ToByteArray());
                writer.Write(row.LastPaidServiceOp);
                writer.Write(row.LastPaidServiceGeneration);
            }
        }

        internal static void Read(BinaryReader reader, WorldDatabase db)
        {
            long length = reader.BaseStream.Length - reader.BaseStream.Position;
            if (length < HeaderBytes || reader.ReadUInt32() != Magic)
                throw new InvalidDataException("Missing or unsupported paid vessel service checkpoint.");
            int count = reader.ReadInt32();
            if (count < 0 || count > MaxVessels || count > db.Vessels.Count ||
                length < HeaderBytes + (long)count * RowBytes)
                throw new InvalidDataException("Invalid paid vessel service checkpoint count.");

            Guid previous = Guid.Empty;
            var applied = new HashSet<ulong>();
            for (int i = 0; i < count; ++i)
            {
                Guid id = new Guid(reader.ReadBytes(16));
                ulong op = reader.ReadUInt64();
                uint generation = reader.ReadUInt32();
                if (id.CompareTo(previous) <= 0 || !db.Vessels.TryGetValue(id, out var vessel) ||
                    !Valid(db, vessel, op, generation) || !applied.Add(op))
                    throw new InvalidDataException("Invalid paid vessel service checkpoint row.");
                vessel.LastPaidServiceOp = op;
                vessel.LastPaidServiceGeneration = generation;
                previous = id;
            }
        }
    }
}
