using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;
using static SailwindCoop.WorldServer.DurableChartSnapshot;

namespace SailwindCoop.WorldServer
{
    // Checkpoint carrier, not an admission or transaction path. Callers
    // must supply the server's committed revision, journal before acknowledging
    // the sender, and remain responsible for current receiver scope on replay.
    // In particular Missing never grants client authorship.
    internal static class DurableChartCheckpoint
    {
        internal const string Sidecar = "world_chart_documents_v1";
        private const uint Magic = 0x31534D43; // CMS1
        private const int HeaderBytes = 6, MaxDocuments = 128, MaxBytes = 4 * 1024 * 1024;

        internal enum ReadStatus { Missing, StaleOrPrivate, Invalid, Available }

        internal static bool TryRecordCommitted(WorldDatabase db, Witness witness, int chartPrefab,
            ulong committedRevision, IReadOnlyList<ChartMark> marks)
        {
            if (!TryStage(db,witness,chartPrefab,committedRevision,marks,out var staged)) return false;
            db.Sidecars[Sidecar] = staged;
            return true;
        }

        internal static bool TryStage(WorldDatabase db, Witness witness, int chartPrefab, ulong committedRevision,
            IReadOnlyList<ChartMark> marks, out byte[] staged, bool replay = false)
        {
            staged = null;
            if ((!replay && !Matches(db, witness, chartPrefab)) || !TryReadRows(db, out var rows) ||
                !TryEncode(witness, committedRevision, marks, out var payload))
                return false;
            if (rows.TryGetValue(witness.Item, out var previous))
            {
                if (previous.Revision >= committedRevision) return false;
                if (replay && (previous.Revision != committedRevision-1 || !TryDecode(previous.Payload,out var old,out _,out _) ||
                    old.WorldId!=witness.WorldId || old.WorldEpoch!=witness.WorldEpoch || old.Item!=witness.Item || old.Prefab!=witness.Prefab ||
                    old.Lifecycle!=witness.Lifecycle || old.Vessel!=witness.Vessel || old.VesselGeneration!=witness.VesselGeneration)) return false;
            }
            else if (replay) return false;

            rows = new SortedDictionary<uint,Row>(rows); // cached read index remains immutable
            // Only a new seed is published as a full checkpoint. WAL updates
            // must retain the exact baseline used during replay.
            if (!rows.ContainsKey(witness.Item))
            {
                foreach (uint id in new List<uint>(rows.Keys))
                    if (db.Items.TryGetValue(id, out var item) && item.Placement == ItemPlacementKind.Tombstone)
                        rows.Remove(id);
                if (rows.Count >= MaxDocuments) return false;
            }
            rows[witness.Item] = new Row(committedRevision, payload);
            int bytes = HeaderBytes;
            foreach (var row in rows.Values) bytes += sizeof(int) + row.Payload.Length;
            if (bytes > MaxBytes) return false;

            using var stream = new MemoryStream(bytes);
            using var writer = new BinaryWriter(stream);
            writer.Write(Magic);
            writer.Write((ushort)rows.Count);
            foreach (var row in rows.Values)
            {
                writer.Write(row.Payload.Length);
                writer.Write(row.Payload);
            }
            staged = stream.ToArray();
            return true;
        }

        // The server has revalidated the current public deck and its active simulator.
        // Never allow a recycled identity, private chart or stale request to seed a rebind.
        internal static bool TryRebind(WorldDatabase db, Witness current, out byte[] staged)
        {
            staged = null;
            if (!Matches(db, current, current.Prefab) || !TryReadRows(db, out var rows) ||
                !rows.TryGetValue(current.Item, out var row) || row.Revision == ulong.MaxValue ||
                !TryDecode(row.Payload, out var prior, out _, out var marks) ||
                prior.Prefab != current.Prefab || prior.Lifecycle != current.Lifecycle ||
                (prior.Vessel == current.Vessel && prior.VesselGeneration >= current.VesselGeneration))
                return false;
            // Only this item's previously committed public marks follow it.
            // Never capture the local map (which may contain private edits).
            return TryStage(db, current, current.Prefab, row.Revision + 1, marks, out staged);
        }

        internal static bool Has(WorldDatabase db, uint item) => TryReadRows(db, out var rows) && rows.ContainsKey(item);

        internal static ReadStatus Read(WorldDatabase db, uint item, int chartPrefab,
            out ulong revision, out ChartMark[] marks)
        {
            revision = 0;
            marks = null;
            if (!TryReadRows(db, out var rows)) return ReadStatus.Invalid;
            if (!rows.TryGetValue(item, out var row)) return ReadStatus.Missing;
            if (!TryDecode(row.Payload, out var witness, out var recoveredRevision, out var recovered))
                return ReadStatus.Invalid;
            if (!Matches(db, witness, chartPrefab)) return ReadStatus.StaleOrPrivate;
            revision = recoveredRevision;
            marks = recovered;
            return ReadStatus.Available;
        }

        private sealed class Cache { internal byte[] Payload; internal Guid World; internal ulong Epoch; internal SortedDictionary<uint,Row> Rows; }
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<WorldDatabase,Cache> Caches = new System.Runtime.CompilerServices.ConditionalWeakTable<WorldDatabase,Cache>();

        private readonly struct Row
        {
            internal readonly ulong Revision;
            internal readonly byte[] Payload;
            internal Row(ulong revision, byte[] payload) { Revision = revision; Payload = payload; }
        }

        private static bool Matches(WorldDatabase db, Witness w, int prefab) =>
            db != null && Guid.TryParse(db.WorldId, out var world) &&
            db.Items.TryGetValue(w.Item, out var item) &&
            db.Vessels.TryGetValue(w.Vessel, out var vessel) &&
            w.Matches(world, db.WorldEpoch, prefab, item, vessel);

        private static bool TryReadRows(WorldDatabase db, out SortedDictionary<uint, Row> rows)
        {
            rows = new SortedDictionary<uint, Row>();
            if (db == null || !db.IsDurableCommandWorld || !Guid.TryParse(db.WorldId, out var world)) return false;
            if (!db.Sidecars.TryGetValue(Sidecar, out var payload)) return true;
            if (payload == null || payload.Length < HeaderBytes || payload.Length > MaxBytes) return false;

            var cache=Caches.GetValue(db,_=>new Cache());
            if(ReferenceEquals(cache.Payload,payload) && cache.World==world && cache.Epoch==db.WorldEpoch){ rows=cache.Rows; return true; }
            using var stream = new MemoryStream(payload, writable: false);
            using var reader = new BinaryReader(stream);
            if (reader.ReadUInt32() != Magic) return false;
            int count = reader.ReadUInt16();
            if (count > MaxDocuments) return false;
            uint last = 0;
            for (int i = 0; i < count; ++i)
            {
                if (stream.Length - stream.Position < sizeof(int)) return false;
                int length = reader.ReadInt32();
                if (length <= 0 || length > DurableChartSnapshot.MaxBytes || length > stream.Length - stream.Position)
                    return false;
                byte[] blob = reader.ReadBytes(length);
                if (!TryDecode(blob, out var w, out var revision, out _) ||
                    w.WorldId != world || w.WorldEpoch != db.WorldEpoch || w.Item <= last)
                    return false;
                rows.Add(w.Item, new Row(revision, blob));
                last = w.Item;
            }
            if(stream.Position!=stream.Length)return false;
            cache.Rows=rows;cache.World=world;cache.Epoch=db.WorldEpoch;cache.Payload=payload;
            return true;
        }
    }
}
