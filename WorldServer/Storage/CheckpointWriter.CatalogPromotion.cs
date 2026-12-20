using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace SailwindCoop.WorldServer
{
    public sealed partial class CheckpointWriter
    {
        private const int MaxCatalogRetainedDirectories = 64;

        internal static CheckpointWriter OpenExistingStoppedWorld(string worldDir)
        {
            if (string.IsNullOrWhiteSpace(worldDir))
                throw new ArgumentException("An explicit source world directory is required.", nameof(worldDir));
            string full = Path.GetFullPath(worldDir);
            if (!Directory.Exists(full)) throw new DirectoryNotFoundException("The selected world directory does not exist.");
            for (var parent = new DirectoryInfo(full); parent != null; parent = parent.Parent)
                if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Stopped-world source folders must not be links.");
            string lockPath = Path.Combine(full, "world.lock");
            if (!File.Exists(lockPath))
                throw new InvalidDataException("A world lock from the source world is required. Stop the server and use a complete copy.");
            if ((File.GetAttributes(lockPath) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The selected world lock must not be a link.");

            // Hold the normal lock inode, without modifying its bytes or
            // creating world/checkpoint folders during inspection and refusal.
            var writer = new CheckpointWriter(full, createDirectories: false)
            {
                _lockStream = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.None),
            };
            try { RequireNoPendingReplacement(full); return writer; }
            catch { writer.Dispose(); throw; }
        }

        internal string RequireStoppedWorldLease()
        {
            if (_disposed || _lockStream == null || _lockStream.CanWrite)
                throw new InvalidOperationException("The existing stopped world must be held exclusively.");
            return _worldDir;
        }

        private Dictionary<int, AtomicCatalogCheckpoint.PackRef> ReadRetainedCatalogPacks(
            GenerationManifest current, ulong epoch, Guid lineage)
        {
            RequireStoppedWorldLease();
            if ((File.GetAttributes(_generationsDir) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The retained generation directory must not be a link.");
            var refs = new Dictionary<int, AtomicCatalogCheckpoint.PackRef>();
            var members = new Dictionary<long, GenerationManifest>();
            int visited = 0;
            foreach (string dir in Directory.EnumerateDirectories(_generationsDir))
            {
                if (++visited > MaxCatalogRetainedDirectories)
                    throw new InvalidDataException("Retained catalog generations exceed the offline inspection limit.");
                string name = Path.GetFileName(dir);
                if (!long.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out long generation) ||
                    generation <= 0 || name != generation.ToString("D6", CultureInfo.InvariantCulture))
                    continue;
                if (generation >= long.MaxValue - 1)
                    throw new InvalidDataException("There is no remaining checkpoint generation number.");
                // A failed attempt can leave a later staged generation. A
                // successful promotion would make it look like retained
                // history on the next pass. Do not select, move or delete it.
                if (generation > current.Generation)
                    throw new InvalidDataException("A newer generation " + generation +
                        " is not published. Verify and resolve the abandoned checkpoint stage offline before promotion.");
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0 ||
                    !TryLoadFromManifestPointerCore(_worldDir, Path.Combine(dir, "manifest.json"),
                        out var db, out _, out var entry, allowPointerBackup: false) ||
                    entry.Generation != generation || entry.WorldId != current.WorldId || db.WorldId != current.WorldId ||
                    db.WorldEpoch != epoch || db.LastOperationId != entry.LastOperationId ||
                    db.LastOperationId > current.LastOperationId || db.ServerTick != entry.ServerTick ||
                    entry.RequiredDurableFeatures != current.RequiredDurableFeatures ||
                    !TemplateMatches(entry, current.TemplateSha256) || AtomicIntentWal.ReadLineage(db) != lineage)
                    throw new InvalidDataException("Cannot verify retained catalog generation " + generation + ".");
                // Ensure a retained checkpoint's required atomic actor rows
                // still have their built-in decoders. No plugin is needed.
                WalTransactionService.CreateStandardReplayRouter(db, null, new ReceiptCache(), null, null, readOnlyMode: true);
                members.Add(generation, entry);

                var selection = AtomicCatalogCheckpoint.Read(db.RequiredDurableFeatures, db.Sidecars);
                foreach (var reference in selection.References)
                {
                    if (refs.TryGetValue(reference.Revision, out var saved))
                    {
                        if (saved.Pin != reference.Pin)
                            throw new InvalidDataException("A retained generation uses a different pin for one atomic catalog revision.");
                        continue;
                    }
                    if (refs.Count == AtomicCatalogCheckpoint.MaxReferences)
                        throw new InvalidDataException("Too many retained atomic catalog revisions.");
                    refs.Add(reference.Revision, reference);
                }
            }

            // Do not ignore a damaged or later checkpoint behind an actual
            // recovery pointer, even if its directory wasn't in the set above.
            foreach (string pointer in new[]
            {
                _currentManifestPath, _currentManifestPath + ".bak", _previousManifestPath, _previousManifestPath + ".bak",
            })
            {
                if (!File.Exists(pointer) && !Directory.Exists(pointer)) continue;
                var entry = GenerationManifest.FromJson(System.Text.Encoding.UTF8.GetString(ReadAllBytesShared(pointer, 64 * 1024)));
                if (entry == null || !members.TryGetValue(entry.Generation, out var valid) || entry.ToJson() != valid.ToJson())
                    throw new InvalidDataException("Cannot verify an existing retained catalog recovery pointer.");
            }

            if (!members.TryGetValue(current.Generation, out var selected) || selected.ToJson() != current.ToJson())
                throw new InvalidDataException("The selected catalog generation is not in the retained checkpoint set.");
            foreach (var reference in refs.Values)
                AtomicCatalogCheckpoint.ReadVerifiedPack(_worldDir, reference);
            return refs;
        }

        private GenerationManifest WriteRevisionOnlyCheckpoint(PortableWorldTransfer.Snapshot cut, byte[] closure)
        {
            RequireStoppedWorldLease();
            var db = cut.Database;
            var manifest = cut.Manifest;
            var receipts = cut.CheckpointReceipts;
            // Do not use promotion to normalize old world files, convert an
            // old character profile, drop receipts, or repair duplicate data.
            if (cut.ThroughOperationId != manifest.LastOperationId ||
                !HashMatches(db.SerializeWorldState(), manifest.WorldStateSha256) ||
                !HashMatches(db.SerializeProfiles(receipts), manifest.ProfilesSha256) ||
                !HashMatches(db.SerializeMarkets(), manifest.MarketsSha256) ||
                !HashMatches(SerializeSidecars(db.Sidecars), manifest.SidecarsSha256))
                throw new InvalidDataException("Equivalent catalog promotion requires a byte-preserving closed checkpoint.");
            if (db.Players.Values.Any(p => p.HasPrivateMissionState) &&
                Path.GetFileName(TemplatePath(_worldDir)) != Pro6TemplateName)
                throw new InvalidDataException("Catalog promotion cannot migrate the private profile layout.");

            LoadCheckpointTemplate(manifest);
            _nextGeneration = checked(manifest.Generation + 1);
            db.Sidecars[AtomicCatalogCheckpoint.SidecarKey] = (byte[])closure.Clone();
            // The one normal checkpoint commit path verifies/flushed packs,
            // uses the current pointer as the publication point and keeps
            // the former cut as a recovery pointer. No WAL or pack is pruned.
            return WriteCheckpoint(db, receipts);
        }

        private static bool HashMatches(byte[] data, string expected) =>
            string.Equals(ComputeSha256Hex(data), expected, StringComparison.OrdinalIgnoreCase);
    }
}
