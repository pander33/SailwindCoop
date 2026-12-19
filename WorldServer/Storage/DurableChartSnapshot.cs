using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // Storage building block only: do not infer acceptance from ChartState's
    // producer/session revision (which is neither a commit nor a durable clock).
    internal static class DurableChartSnapshot
    {
        private const uint Magic = 0x31544344; // DCT1
        private const int HeaderBytes = 70, RowBytes = 33;
        internal const int MaxMarks = 4096;
        internal const int MaxBytes = HeaderBytes + MaxMarks * RowBytes;

        internal readonly struct Witness
        {
            internal readonly ulong WorldEpoch;
            internal readonly uint Item, Lifecycle, VesselGeneration;
            internal readonly int Prefab;
            internal readonly Guid WorldId, Vessel;

            internal Witness(Guid world, ulong epoch, uint item, int prefab, uint lifecycle, Guid vessel, uint generation)
            {
                WorldId = world; WorldEpoch = epoch; Item = item; Prefab = prefab; Lifecycle = lifecycle;
                Vessel = vessel; VesselGeneration = generation;
            }

            internal bool Valid => WorldId != Guid.Empty && WorldEpoch != 0 && Item != 0 && Item <= int.MaxValue &&
                Prefab >= 0 && Lifecycle != 0 && Vessel != Guid.Empty && VesselGeneration != 0;

            // The caller must attest the native chart prefab with a separately verified catalog.
            // Verify against authoritative item placement again at read, not only when writing.
            internal bool Matches(Guid world, ulong epoch, int catalogChartPrefab, ItemRecord item, VesselRecord vessel) =>
                Valid && world == WorldId && epoch == WorldEpoch && catalogChartPrefab == Prefab &&
                item != null && item.ItemId == Item && item.PrefabIndex == Prefab &&
                item.LifecycleRevision == Lifecycle && item.IsSold && item.MissionIndex < 0 &&
                item.AccessMode == ItemAccessMode.Public && item.Placement == ItemPlacementKind.VesselDeck &&
                item.ParentItemId == 0 && item.HolderPlayerId == Guid.Empty && item.VesselId == Vessel &&
                vessel != null && vessel.VesselId == Vessel && vessel.Generation == VesselGeneration;
        }

        internal static bool TryEncode(Witness stamp, ulong serverRevision, IReadOnlyList<ChartMark> marks,
            out byte[] payload)
        {
            payload = null;
            if (!stamp.Valid || serverRevision == 0 || marks == null || marks.Count > MaxMarks) return false;
            using var stream = new MemoryStream(HeaderBytes + marks.Count * RowBytes);
            using var w = new BinaryWriter(stream);
            w.Write(Magic); w.Write(stamp.WorldId.ToByteArray()); w.Write(stamp.WorldEpoch); w.Write(stamp.Item); w.Write(stamp.Prefab);
            w.Write(stamp.Lifecycle); w.Write(stamp.Vessel.ToByteArray()); w.Write(stamp.VesselGeneration);
            w.Write(serverRevision); w.Write((ushort)marks.Count);
            var ids = new HashSet<ulong>();
            // Preserve row ordering including ties. An empty complete revision is a real
            // deletion baseline, distinct from no document and invalid/truncated data.
            for (int i = 0; i < marks.Count; ++i)
            {
                var m = marks[i];
                if (!ValidMark(m) || !ids.Add(m.Id)) return false;
                w.Write(m.Id); w.Write(m.Order); w.Write(m.Point ? (byte)1 : (byte)0);
                w.Write(m.X); w.Write(m.Y); w.Write(m.EndX); w.Write(m.EndY); w.Write(m.Color);
            }
            payload = stream.ToArray();
            return true;
        }

        internal static bool TryDecode(byte[] payload, out Witness stamp, out ulong serverRevision, out ChartMark[] marks)
        {
            stamp = default; serverRevision = 0; marks = null;
            if (payload == null || payload.Length < HeaderBytes || payload.Length > MaxBytes) return false;
            using var stream = new MemoryStream(payload, writable: false);
            using var r = new BinaryReader(stream);
            if (r.ReadUInt32() != Magic) return false;
            var w = new Witness(new Guid(r.ReadBytes(16)), r.ReadUInt64(), r.ReadUInt32(), r.ReadInt32(), r.ReadUInt32(),
                new Guid(r.ReadBytes(16)), r.ReadUInt32());
            ulong revision = r.ReadUInt64();
            int count = r.ReadUInt16();
            if (!w.Valid || revision == 0 || count > MaxMarks || payload.Length != HeaderBytes + count * RowBytes)
                return false;
            var result = new ChartMark[count];
            var ids = new HashSet<ulong>();
            for (int i = 0; i < count; ++i)
            {
                var m = new ChartMark { Id = r.ReadUInt64(), Order = r.ReadUInt32() };
                byte kind = r.ReadByte();
                if (kind > 1) return false;
                m.Point = kind == 1;
                m.X = r.ReadSingle(); m.Y = r.ReadSingle(); m.EndX = r.ReadSingle(); m.EndY = r.ReadSingle();
                m.Color = r.ReadInt32();
                if (!ValidMark(m) || !ids.Add(m.Id)) return false;
                result[i] = m;
            }
            stamp = w; serverRevision = revision; marks = result;
            return true;
        }

        private static bool ValidMark(ChartMark m) => m != null && m.Id != 0 &&
            Finite(m.X) && Finite(m.Y) && Finite(m.EndX) && Finite(m.EndY);
        private static bool Finite(float x) => !(float.IsNaN(x) || float.IsInfinity(x));
    }
}
