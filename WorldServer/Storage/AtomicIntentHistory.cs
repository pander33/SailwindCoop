using System;
using System.Collections.Generic;
using System.IO;

namespace SailwindCoop.WorldServer
{
    internal sealed partial class AtomicIntentWal
    {
        private const string ParentPrefix = "aoi-parent1-";
        private const int MaximumParentDepth = 64;

        internal readonly struct ParentProvenance
        {
            internal readonly Guid WorldId, ChildLineage, ParentLineage;
            internal readonly ulong Epoch, ParentCut;
            internal readonly long Generation;
            internal ParentProvenance(Guid world, ulong epoch, Guid child, Guid parent, long generation, ulong cut)
            { WorldId = world; Epoch = epoch; ChildLineage = child; ParentLineage = parent; Generation = generation; ParentCut = cut; }
        }

        private static string ParentKey(Guid child) => ParentPrefix + child.ToString("N");
        private static byte[] EncodeParent(ParentProvenance p)
        {
            using var stream = new MemoryStream();
            using (var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, true))
            {
                w.Write((byte)1); w.Write(p.WorldId.ToByteArray()); w.Write(p.Epoch); w.Write(p.ChildLineage.ToByteArray());
                w.Write(p.ParentLineage.ToByteArray()); w.Write(p.Generation); w.Write(p.ParentCut);
            }
            return stream.ToArray();
        }
        internal static bool TryReadParent(WorldDatabase db, Guid child, out ParentProvenance parent) =>
            TryReadParent(db.WorldId, db.WorldEpoch, db.Sidecars, child, out parent);

        private static bool TryReadParent(string worldId, ulong epoch, IReadOnlyDictionary<string, byte[]> sidecars,
            Guid child, out ParentProvenance parent)
        {
            parent = default;
            if (!sidecars.TryGetValue(ParentKey(child), out var bytes)) return false;
            if (bytes == null || bytes.Length != 73) throw AtomicIntentCodec.Bad();
            using var r = new BinaryReader(new MemoryStream(bytes, false));
            if (r.ReadByte() != 1) throw AtomicIntentCodec.Bad();
            parent = new ParentProvenance(new Guid(r.ReadBytes(16)), r.ReadUInt64(), new Guid(r.ReadBytes(16)),
                new Guid(r.ReadBytes(16)), r.ReadInt64(), r.ReadUInt64());
            if (!Guid.TryParse(worldId, out var world) || world == Guid.Empty || parent.WorldId != world ||
                epoch == 0 || parent.Epoch != epoch || parent.ChildLineage != child ||
                parent.ParentLineage == Guid.Empty || parent.ParentLineage == child || parent.Generation <= 0)
                throw AtomicIntentCodec.Bad();
            return true;
        }

        private static Dictionary<Guid, ulong> LineageCuts(WorldDatabase db) =>
            LineageCuts(db.WorldId, db.WorldEpoch, db.LastOperationId, db.Sidecars);

        private static Dictionary<Guid, ulong> LineageCuts(string world, ulong epoch, ulong cut,
            IReadOnlyDictionary<string, byte[]> sidecars)
        {
            var result = new Dictionary<Guid, ulong>();
            Guid cursor = ReadLineage(sidecars);
            for (;;)
            {
                if (result.Count > MaximumParentDepth || result.ContainsKey(cursor)) throw AtomicIntentCodec.Bad();
                result.Add(cursor, cut);
                if (!TryReadParent(world, epoch, sidecars, cursor, out var parent)) break;
                if (parent.ParentCut > cut) throw AtomicIntentCodec.Bad();
                cursor = parent.ParentLineage; cut = parent.ParentCut;
            }
            return result;
        }

        // The archive writer already verified the captured sidecar pack against the closed
        // checkpoint. It need not reconstruct another full world just to check the limits
        // of a historical fork. A published checkpoint has materialized its projections.
        internal static void RequireHistoricalForkCapacity(string world, ulong epoch, ulong cut,
            IReadOnlyDictionary<string, byte[]> savedSidecars) => HistoricalForkParents(world, epoch, cut, savedSidecars);

        private static Dictionary<Guid, ulong> HistoricalForkParents(string world, ulong epoch, ulong cut,
            IReadOnlyDictionary<string, byte[]> savedSidecars)
        {
            if (!Guid.TryParse(world, out var worldId) || worldId == Guid.Empty || epoch == 0)
                throw AtomicIntentCodec.Bad();
            if (savedSidecars.Count >= CheckpointWriter.MaxSidecarEntries)
                throw new InvalidDataException("No free checkpoint sidecar for historical backup restore.");
            var history = LineageCuts(world, epoch, cut, savedSidecars);
            if (history.Count > MaximumParentDepth)
                throw new InvalidDataException("Historical backup restore would exceed the lineage depth.");
            return history;
        }

        // Applied only to a fully verified, private, disconnected historical checkpoint candidate.
        // Never rewrites the source. Normal restart / one-writer full transfer keeps its original lineage.
        internal static WorldDatabase ForkVerifiedHistoricalSnapshot(WorldDatabase source, long generation, ulong verifiedCut)
        {
            if (source == null || (source.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) == 0 ||
                generation <= 0 || source.LastOperationId != verifiedCut || !Guid.TryParse(source.WorldId, out var world) ||
                world == Guid.Empty) throw AtomicIntentCodec.Bad();
            var history = HistoricalForkParents(source.WorldId, source.WorldEpoch, verifiedCut, source.Sidecars);
            if (!CheckpointWriter.HasSidecarRoom(source, 1))
                throw new InvalidDataException("No free checkpoint sidecar for historical backup restore.");
            var parent = ReadLineage(source);
            var child = Guid.NewGuid();
            if (history.ContainsKey(child) || source.Sidecars.ContainsKey(ParentKey(child))) throw AtomicIntentCodec.Bad();
            var next = source.CloneSnapshot();
            next.Sidecars.Add(ParentKey(child), EncodeParent(new ParentProvenance(world, source.WorldEpoch, child, parent, generation, verifiedCut)));
            next.Sidecars[LineageKey] = child.ToByteArray();
            return next;
        }
    }
}
