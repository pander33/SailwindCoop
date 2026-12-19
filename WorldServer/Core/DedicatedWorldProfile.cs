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
            DurableWorldFeatures.CompleteNativeConsumptionV1;

        internal static void RequireWorldId(string id)
        {
            if (!Guid.TryParse(id, out var guid) || guid == Guid.Empty)
                throw new InvalidDataException("A Dedicated world requires a non-empty UUID as WorldId. Use WorldName for a display name.");
        }

        // Used before writing a generated config and again under the world lock at open.
        // A missing marker is not a request to create a fresh world over existing data.
        internal static void Preflight(string directory, ServerConfig config)
        {
            if (IsInitializedOrIncomplete(directory))
            {
                if (!CheckpointWriter.HasDurableCommandLayoutIn(directory) ||
                    DurableWorldLayout.Decode(CheckpointWriter.ReadVerifiedDurableCommandMarker(directory)) != RequiredFeatures ||
                    !CheckpointWriter.TryLoadLatestValidReadOnly(directory, out var db, out _, out var manifest))
                    throw Incompatible();
                RequirePlayableCheckpoint(db, manifest);
            }
            else if (!ServerConfig.IsPlaceholderOrEmptyWorldId(config.WorldId))
                RequireWorldId(config.WorldId);
        }

        // Do not mistake a partial copy of a world for a blank directory. Empty standard
        // storage directories and an open lock file are normal during a first launch.
        internal static bool IsInitializedOrIncomplete(string directory)
        {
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
                db.RequiredDurableFeatures != RequiredFeatures || manifest.RequiredDurableFeatures != RequiredFeatures ||
                !string.Equals(db.WorldId, manifest.WorldId, StringComparison.Ordinal))
                throw Incompatible();
            RequireWorldId(db.WorldId);
        }

        private static InvalidDataException Incompatible() => new InvalidDataException(
            "This world is not in the current Dedicated format. No migration or replacement was performed. " +
            "Keep the original folder; select a new world directory or restore a backup from a matching Dedicated build.");
    }
}
