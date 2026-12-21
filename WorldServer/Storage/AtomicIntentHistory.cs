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
        internal static bool TryReadParent(WorldDatabase db, Guid child, out ParentProvenance parent)
        {
            parent = default;
            if (!db.Sidecars.TryGetValue(ParentKey(child), out var bytes)) return false;
            if (bytes == null || bytes.Length != 73) throw AtomicIntentCodec.Bad();
            using var r = new BinaryReader(new MemoryStream(bytes, false));
            if (r.ReadByte() != 1) throw AtomicIntentCodec.Bad();
            parent = new ParentProvenance(new Guid(r.ReadBytes(16)), r.ReadUInt64(), new Guid(r.ReadBytes(16)),
                new Guid(r.ReadBytes(16)), r.ReadInt64(), r.ReadUInt64());
            if (!Guid.TryParse(db.WorldId, out var world) || world == Guid.Empty || parent.WorldId != world ||
                db.WorldEpoch == 0 || parent.Epoch != db.WorldEpoch || parent.ChildLineage != child ||
                parent.ParentLineage == Guid.Empty || parent.ParentLineage == child || parent.Generation <= 0)
                throw AtomicIntentCodec.Bad();
            return true;
        }

        private static Dictionary<Guid, ulong> LineageCuts(WorldDatabase db)
        {
            var result = new Dictionary<Guid, ulong>();
            Guid cursor = ReadLineage(db);
            ulong cut = db.LastOperationId;
            for (;;)
            {
                if (result.Count > MaximumParentDepth || result.ContainsKey(cursor)) throw AtomicIntentCodec.Bad();
                result.Add(cursor, cut);
                if (!TryReadParent(db, cursor, out var parent)) break;
                if (parent.ParentCut > cut) throw AtomicIntentCodec.Bad();
                cursor = parent.ParentLineage; cut = parent.ParentCut;
            }
            return result;
        }

        // Applied only to a fully verified, private, disconnected historical checkpoint candidate.
        // Never rewrites the source. Normal restart / one-writer full transfer keeps its original lineage.
        internal static WorldDatabase ForkVerifiedHistoricalSnapshot(WorldDatabase source, long generation, ulong verifiedCut)
        {
            if (source == null || (source.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) == 0 ||
                generation <= 0 || source.LastOperationId != verifiedCut || source.Sidecars.Count >= WorldDatabase.MaxInlineSidecarEntries) throw AtomicIntentCodec.Bad();
            var history = LineageCuts(source);
            if (history.Count > MaximumParentDepth || !Guid.TryParse(source.WorldId, out var world) || world == Guid.Empty) throw AtomicIntentCodec.Bad();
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
