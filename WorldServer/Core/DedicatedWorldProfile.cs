using System;
using System.IO;

namespace SailwindCoop.WorldServer
{
    // One playable world contract. Offline inspection/backup are not game hosts.
    internal static class DedicatedWorldProfile
    {
        internal const DurableWorldFeatures RequiredFeatures = DurableWorldFeatures.HandTransfersV1 |
            DurableWorldFeatures.NativeConsumptionV1 | DurableWorldFeatures.NativeWaterV1 |
            DurableWorldFeatures.DeckCharts | DurableWorldFeatures.ScopedAuthorityV1 |
            DurableWorldFeatures.CompleteNativeConsumptionV1 | DurableWorldFeatures.StrangeMushroomDeliveryV1;

        internal static bool IsPlayableLayout(DurableWorldFeatures features) =>
            (features & ~DurableWorldLayout.Promotable) == RequiredFeatures;

        internal static void RequireWorldId(string id)
        {
            if (!Guid.TryParse(id, out var guid) || guid == Guid.Empty)
                throw new InvalidDataException("A Dedicated world requires a non-empty UUID as WorldId. Use WorldName for a display name.");
        }

        // Used before writing a generated config and again under the world lock at open.
        // A missing marker is not a request to create a fresh world over existing data.
        internal static void Preflight(string directory, ServerConfig config, PlayableWorldSelection selection = null,
            bool explicitImport = false)
        {
            RejectRawImport(config);
            if (StoppedWorldPackProof.MarkerExists(directory, CheckpointWriter.WorldPackStageMarker) ||
                StoppedWorldPackProof.MarkerExists(directory, StoppedWorldPackProof.SoloImportReceipt) ||
                SoloActiveProof.ReadIfCompleted(directory) != null)
                throw new InvalidDataException("This world is staged offline and cannot be opened on the ordinary Dedicated path.");
            if (IsInitializedOrIncomplete(directory))
            {
                if (explicitImport) throw ImportOverExistingWorld();
                var activation = StoppedWorldPackProof.ReadCompletedActivationIfPresent(directory);
                WorldDatabase db;
                GenerationManifest manifest;
                if (!HasCurrentMarker(directory) ||
                    !(activation == null
                        ? CheckpointWriter.TryLoadLatestValidReadOnly(directory, out db, out _, out manifest)
                        : CheckpointWriter.TryLoadActivatedCurrentReadOnly(directory, out db, out _, out manifest)))
                    throw Incompatible();
                RequirePlayableCheckpoint(db, manifest);
                activation?.VerifySelectedCheckpoint(db, manifest);
                selection?.Verify(db, manifest);
            }
            else
            {
                selection?.Verify(null, null);
                if (!ServerConfig.IsPlaceholderOrEmptyWorldId(config.WorldId))
                    RequireWorldId(config.WorldId);
                if (!explicitImport) RejectDroppedSave(directory, config);
            }
        }

        // This only selects the config grammar. Opening/inspecting a world
        // still requires validating the selected checkpoint and its marker.
        internal static bool HasCurrentMarker(string directory) =>
            CheckpointWriter.HasDurableCommandLayoutIn(directory) &&
            IsPlayableLayout(DurableWorldLayout.Decode(CheckpointWriter.ReadVerifiedDurableCommandMarker(directory)));

        private const string RawImportRefusal =
            "A save is imported only on request. Start a new world directory once with --import-save <slot*.save>, " +
            "or use Sailwind's F8 > Settings > Export World Pack. The source save was not modified.";

        internal static InvalidDataException ImportOverExistingWorld() => new InvalidDataException(
            "--import-save creates a new world and this directory already has one. Select a new world directory. Nothing was changed.");

        internal static void RejectRawImport(ServerConfig config)
        {
            if (!string.IsNullOrWhiteSpace(config?.ImportSave) || !string.IsNullOrWhiteSpace(config?.ImportSavePath))
                throw new InvalidDataException(RawImportRefusal);
        }

        internal static void RejectDroppedSave(string directory, ServerConfig config)
        {
            if (VanillaSaveImporter.FindDroppedSaveFile(directory, null, config.SecondarySaveSearchDir) != null)
                throw new InvalidDataException(RawImportRefusal);
        }

        // Do not mistake a partial copy of a world for a blank directory. Empty standard
        // storage directories and an open lock file are normal during a first launch.
        internal static bool IsInitializedOrIncomplete(string directory)
        {
            if (StoppedWorldPackProof.HasActivationEvidence(directory)) return true;
            foreach (string name in new[] { "current.manifest", "previous.manifest", "current.manifest.bak",
                "previous.manifest.bak", "template.save", "template.save.bak", CheckpointWriter.Pro6TemplateName, "plugin_data" })
            {
                string path = Path.Combine(directory, name);
                if (File.Exists(path) || Directory.Exists(path)) return true;
            }
            foreach (string name in new[] { "generations", "operations" })
            {
                string path = Path.Combine(directory, name);
                if (File.Exists(path)) return true;
                if (!Directory.Exists(path)) continue;
                using (var entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator())
                    if (entries.MoveNext()) return true;
            }
            return false;
        }

        internal static void RequirePlayableCheckpoint(WorldDatabase db, GenerationManifest manifest)
        {
            if (!db.IsDurableCommandWorld || manifest.VerifiedWorldStateVersion != WorldDatabase.DurableCommandSchemaVersion ||
                !IsPlayableLayout(db.RequiredDurableFeatures) || manifest.RequiredDurableFeatures != db.RequiredDurableFeatures ||
                !string.Equals(db.WorldId, manifest.WorldId, StringComparison.Ordinal))
                throw Incompatible();
            RequireWorldId(db.WorldId);
        }

        private static InvalidDataException Incompatible() => new InvalidDataException(
            "This world is not in the current Dedicated format. No migration or replacement was performed. " +
            "Keep the original folder; select a new world directory or restore a backup from a matching Dedicated build.");
    }
}
