using System;
using System.IO;
using System.Linq;

namespace SailwindCoop.WorldServer
{
    public sealed partial class CheckpointWriter
    {
        // Internal offline qualification only. No configuration key, host startup
        // hook or gameplay route selects this layout or invokes this operation.
        internal static class AtomicCatalogPromotion
        {
            internal readonly struct ClosedCut
            {
                internal readonly Guid WorldId, Lineage;
                internal readonly ulong Epoch, OperationId;
                internal readonly long Generation;
                internal readonly string ManifestFingerprint;
                internal ClosedCut(Guid worldId, ulong epoch, Guid lineage, GenerationManifest verified)
                {
                    if (verified == null) throw new ArgumentNullException(nameof(verified));
                    WorldId = worldId; Epoch = epoch; Lineage = lineage;
                    Generation = verified.Generation; OperationId = verified.LastOperationId;
                    ManifestFingerprint = verified.DurableFingerprint();
                }
            }

            // Detached inspection works with no installed planner or plugin loader.
            internal static AtomicCatalogManifestV1 InspectSelected(string worldDir, ClosedCut expected)
            {
                using var stopped = CheckpointWriter.OpenExistingStoppedWorld(worldDir);
                var cut = ReadExactClosedCut(stopped, expected);
                var selected = ReadSelectedReference(cut.Database);
                return AtomicCatalogPackStore.ReadSelected(stopped.RequireStoppedWorldLease(), selected.Revision, selected.Pin);
            }

            // One readiness check, not authorization to host/play: the caller has
            // independently verified the installed source bindings and registrar.
            // Never return the runtime handle after dropping the offline lease.
            internal static AtomicCatalogManifestV1 RequireSelectedProviders(string worldDir, ClosedCut expected,
                AtomicCatalogRegistryV1 installed)
            {
                using var stopped = CheckpointWriter.OpenExistingStoppedWorld(worldDir);
                var cut = ReadExactClosedCut(stopped, expected);
                var selected = ReadSelectedReference(cut.Database);
                return AtomicInstalledCatalogV1.Bind(installed, selected.Revision, selected.Pin).Manifest;
            }

            internal static GenerationManifest PromoteEquivalentRevision(string worldDir, ClosedCut expected,
                AtomicCatalogCheckpoint.PackRef candidate, AtomicCatalogRegistryV1 installed)
            {
                using var stopped = CheckpointWriter.OpenExistingStoppedWorld(worldDir);
                var cut = ReadExactClosedCut(stopped, expected);
                if (cut.HasCurrentOpenAtomicIntent)
                    throw new InvalidDataException("A current atomic intent is still open. Resolve it through the old catalog before promotion.");

                var retained = stopped.ReadRetainedCatalogPacks(cut.Manifest, expected.Epoch, expected.Lineage);
                if (candidate.Revision <= retained.Keys.Max() || retained.Count >= AtomicCatalogCheckpoint.MaxReferences)
                    throw new InvalidDataException("Equivalent promotion requires an unused newer catalog revision and room to retain every prior pin.");

                string lockedWorld = stopped.RequireStoppedWorldLease();
                var active = ReadSelectedReference(cut.Database);
                var oldPack = AtomicCatalogPackStore.ReadSelected(lockedWorld, active.Revision, active.Pin);
                var proposed = AtomicCatalogPackStore.ReadSelected(lockedWorld, candidate.Revision, candidate.Pin);
                if (!oldPack.IsEquivalentExceptRevision(proposed))
                    throw new InvalidDataException("Changing catalog content requires explicit live-state mappings; only an equivalent revision can be selected here.");
                AtomicInstalledCatalogV1.Bind(installed, candidate.Revision, candidate.Pin);

                // Never drop existing references or place a staged file ourselves.
                // Source provenance, contents, archived outcomes and actual state stay the same.
                retained.Add(candidate.Revision, candidate);
                byte[] closure = AtomicCatalogCheckpoint.Encode(candidate.Revision, retained.Values.ToArray());
                return stopped.WriteRevisionOnlyCheckpoint(cut, closure);
            }

            private static AtomicCatalogCheckpoint.PackRef ReadSelectedReference(WorldDatabase db)
            {
                var selection = AtomicCatalogCheckpoint.Read(db.RequiredDurableFeatures, db.Sidecars);
                return selection.References.Single(row => row.Revision == selection.SelectedRevision);
            }

            private static PortableWorldTransfer.Snapshot ReadExactClosedCut(CheckpointWriter stopped, ClosedCut expected)
            {
                // No operator configuration is read or written. Replay is detached
                // and any tail bars promotion; the exact world is identified below.
                if (expected.ManifestFingerprint == null)
                    throw new InvalidDataException("A verified observed checkpoint is required for catalog selection.");
                var cut = PortableWorldTransfer.ReadSnapshotLocked(stopped, new ServerConfig { WorldId = "" },
                    includeCatalogEvidence: true, expectedManifestFingerprint: expected.ManifestFingerprint);
                var db = cut.Database;
                if (!AtomicCatalogCheckpoint.IsRequired(db.RequiredDurableFeatures))
                    throw new InvalidDataException("This world does not use a marked atomic catalog checkpoint.");
                if (!Guid.TryParse(db.WorldId, out var identity) || identity == Guid.Empty || identity != expected.WorldId ||
                    db.WorldEpoch != expected.Epoch || AtomicIntentWal.ReadLineage(db) != expected.Lineage ||
                    cut.Manifest.Generation != expected.Generation || cut.Manifest.LastOperationId != expected.OperationId)
                    throw new InvalidDataException("The selected closed world, lineage, generation or operation cut has changed.");
                if (cut.ThroughOperationId != cut.Manifest.LastOperationId)
                    throw new InvalidDataException("There is a newer committed journal tail. Checkpoint and stop under the current catalog before promotion.");
                return cut;
            }
        }
    }
}
