#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace SailwindCoop.WorldServer
{
    internal readonly struct EmbeddedSavedWorldHint
    {
        internal readonly Guid WorldId;
        internal readonly long Generation;
        internal readonly bool RequiresStandaloneForServerPlugins;
        internal bool CanChooseForEmbedded => !RequiresStandaloneForServerPlugins;

        internal EmbeddedSavedWorldHint(Guid worldId, long generation, bool requiresStandaloneForServerPlugins)
        { WorldId = worldId; Generation = generation; RequiresStandaloneForServerPlugins = requiresStandaloneForServerPlugins; }
    }

    internal sealed class EmbeddedSavedWorldListing
    {
        internal readonly IReadOnlyList<EmbeddedSavedWorldHint> Worlds;
        internal readonly bool Skipped, Limited, Unavailable;

        internal EmbeddedSavedWorldListing(List<EmbeddedSavedWorldHint> worlds, bool skipped = false,
            bool limited = false, bool unavailable = false)
        { Worlds = worlds.AsReadOnly(); Skipped = skipped; Limited = limited; Unavailable = unavailable; }

        internal bool HasEmbeddedCandidate(Guid id)
        {
            foreach (var world in Worlds)
                if (world.WorldId == id) return world.CanChooseForEmbedded;
            return false;
        }
    }

    public sealed partial class CheckpointWriter
    {
        internal const int PrivateQaWorldListEntryLimit = 128;
        internal const int PrivateQaWorldListCandidateLimit = 16;
        private const int PrivateQaWorldListManifestBytes = 64 * 1024;
        private const int PrivateQaWorldListSidecarBytes = 4 * 1024 * 1024;

        // A bounded inspection, not storage selection or a promise to continue.
        // Never load profiles, markets, WAL, or template data just to show a UUID.
        internal static EmbeddedSavedWorldListing ReadPrivateQaSavedWorlds(string localWorldRoot, Guid ownerId, string publicKey)
        {
            var worlds = new List<EmbeddedSavedWorldHint>();
            if (string.IsNullOrWhiteSpace(localWorldRoot) || ownerId == Guid.Empty || publicKey?.Length != 64)
                return new EmbeddedSavedWorldListing(worlds, unavailable: true);
            try
            {
                string root = Path.GetFullPath(localWorldRoot);
                try { EmbeddedOwnedWorld.RequireUnlinkedDirectory(root, allowMissing: false); }
                catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
                { return new EmbeddedSavedWorldListing(worlds); }

                bool skipped = false, limited = false;
                int visited = 0, candidates = 0;
                foreach (string path in Directory.EnumerateFileSystemEntries(root))
                {
                    if (++visited > PrivateQaWorldListEntryLimit) { limited = true; break; }
                    string name = Path.GetFileName(path);
                    if (!Guid.TryParseExact(name, "N", out var id) || id == Guid.Empty ||
                        !string.Equals(name, id.ToString("N"), StringComparison.Ordinal)) continue;
                    if (++candidates > PrivateQaWorldListCandidateLimit) { limited = true; break; }
                    try
                    {
                        // This existing read-only lease opens the regular lock
                        // file exclusively, without creating or changing it.
                        using var stopped = OpenExistingStoppedWorld(path);
                        var hint = stopped.ReadPrivateQaSavedWorldHint(id, ownerId, publicKey);
                        if (hint.HasValue) worlds.Add(hint.Value);
                    }
                    catch (Exception e) when (IsPrivateQaWorldListReadFailure(e)) { skipped = true; }
                }

                // Deterministic display, not a pre-selected or most recent world.
                worlds.Sort((a, b) => a.WorldId.CompareTo(b.WorldId));
                return new EmbeddedSavedWorldListing(worlds, skipped, limited);
            }
            catch (Exception e) when (IsPrivateQaWorldListReadFailure(e))
            {
                // Enumeration may fail mid-scan. Do not retain a partial result.
                worlds.Clear();
                return new EmbeddedSavedWorldListing(worlds, unavailable: true);
            }
        }

        private EmbeddedSavedWorldHint? ReadPrivateQaSavedWorldHint(Guid id, Guid ownerId, string publicKey)
        {
            string root = RequireStoppedWorldLease();
            if (SoloActiveProof.ReadIfCompleted(root) == null)
                RequireUnstagedForHosting(root);
            // The primary pointer alone elects the cut. Don't show previous or
            // staging generations as saved worlds if the current one is absent.
            var manifest = ReadPrivateQaListManifest(_currentManifestPath);
            if (manifest == null || manifest.WorldId != id.ToString("N") || manifest.Generation <= 0 ||
                manifest.Generation >= long.MaxValue - 1 ||
                manifest.SchemaVersion != WorldDatabase.DurableCommandSchemaVersion ||
                manifest.RequiredDurableFeatures != DedicatedWorldProfile.RequiredFeatures)
                throw new InvalidDataException("This world has no current Dedicated checkpoint.");

            string generation = Path.Combine(_generationsDir, manifest.Generation.ToString("D6", CultureInfo.InvariantCulture));
            string sidecars = Path.Combine(generation, "sidecars");
            EmbeddedOwnedWorld.RequireUnlinkedDirectory(sidecars, allowMissing: false);
            var expected = ReadPrivateQaListManifest(Path.Combine(generation, "manifest.json"));
            if (expected == null || !string.Equals(expected.ToJson(), manifest.ToJson(), StringComparison.Ordinal) ||
                !DedicatedWorldProfile.HasCurrentMarker(root))
                throw new InvalidDataException("This saved generation does not match the current Dedicated checkpoint.");

            byte[] pack = ReadPrivateQaListFile(Path.Combine(sidecars, "sidecars.pack"), PrivateQaWorldListSidecarBytes);
            if (!HashMatches(pack, manifest.SidecarsSha256) ||
                !DeserializeSidecars(pack, requireCanonical: true).TryGetValue(EmbeddedWorldOrigin.SidecarKey, out var saved) ||
                !EmbeddedWorldOrigin.TryDecode(saved, out var origin) || origin.WorldId != id)
                throw new InvalidDataException("This saved generation has no verified Embedded origin.");
            if (origin.OwnerPlayerId != ownerId || !string.Equals(origin.OwnerPublicKey, publicKey, StringComparison.Ordinal))
                return null; // Neither the UUID nor a per-world diagnostic for a different owner is listed.
            // Cheap completeness check only; contents, layout of the player
            // records, epoch and the current cut are all verified on Continue.
            RequirePrivateQaListMember(Path.Combine(generation, "world-state.bin"));
            RequirePrivateQaListMember(Path.Combine(generation, "profiles.bin"));
            RequirePrivateQaListMember(Path.Combine(generation, "markets.bin"));
            RequirePrivateQaListMember(TemplatePath(root));

            // Only a verified owner can inspect this primary, while its
            // existing stopped lease is held. Do not retain config data or
            // inspect any plugin paths; this is only a library hint.
            string configPath = Path.Combine(root, "server.config.json");
            var config = ServerConfig.ReadPrivateQaWorldListPrimaryConfig(configPath);
            if (!string.Equals(config.WorldId, manifest.WorldId, StringComparison.Ordinal) ||
                !config.PointsAtWorld(configPath, root))
                throw new InvalidDataException("The primary configuration does not describe this stopped world.");
            return new EmbeddedSavedWorldHint(id, manifest.Generation,
                PlayableWorldStartup.RequiresStandaloneForServerPlugins(config));
        }

        private static GenerationManifest ReadPrivateQaListManifest(string path)
        {
            string json = Encoding.UTF8.GetString(ReadPrivateQaListFile(path, PrivateQaWorldListManifestBytes));
            if (!HasPrivateQaFlatManifestShape(json))
                throw new InvalidDataException("A saved-world listing needs a flat checkpoint manifest.");
            return GenerationManifest.FromJson(json);
        }

        // GenerationManifest is a single object of scalars. Bound the depth
        // before passing listing files to the shared parser; it still validates
        // all syntax and fields. Ignore punctuation in strings and in the
        // legacy comments that parser treats as whitespace.
        private static bool HasPrivateQaFlatManifestShape(string json)
        {
            bool open = false, closed = false, quoted = false;
            for (int i = 0; i < json.Length; ++i)
            {
                char c = json[i];
                if (quoted)
                {
                    if (c == '\\')
                    {
                        if (++i == json.Length) return false;
                    }
                    else if (c == '"') quoted = false;
                    continue;
                }

                if (c == '/' && i + 1 < json.Length)
                {
                    if (json[i + 1] == '/')
                    {
                        ++i;
                        while (i + 1 < json.Length && json[i + 1] != '\r' && json[i + 1] != '\n') ++i;
                        continue;
                    }
                    if (json[i + 1] == '*')
                    {
                        int end = json.IndexOf("*/", i + 2, StringComparison.Ordinal);
                        if (end < 0) return false;
                        i = end + 1;
                        continue;
                    }
                }

                if (c == '{')
                {
                    if (open || closed) return false;
                    open = true;
                }
                else if (c == '}')
                {
                    if (!open) return false;
                    open = false;
                    closed = true;
                }
                else if (c == '[' || c == ']') return false;
                else if (c == '"')
                {
                    if (!open) return false;
                    quoted = true;
                }
                else if (!open && !char.IsWhiteSpace(c) && !(i == 0 && c == '\uFEFF')) return false;
            }
            return closed && !quoted;
        }

        private static void RequirePrivateQaListMember(string path)
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                new FileInfo(path).Length <= 0)
                throw new InvalidDataException("A saved-world listing needs nonempty regular checkpoint files.");
        }

        private static byte[] ReadPrivateQaListFile(string path, int maximumBytes)
        {
            RequirePrivateQaListMember(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            long length = stream.Length;
            if (length <= 0 || length > maximumBytes) throw new InvalidDataException("A listing file exceeds its read bound.");
            var bytes = new byte[(int)length];
            for (int offset = 0; offset < bytes.Length;)
            {
                int read = stream.Read(bytes, offset, bytes.Length - offset);
                if (read == 0) throw new EndOfStreamException();
                offset += read;
            }
            if (stream.ReadByte() != -1) throw new InvalidDataException("A listing file changed during inspection.");
            return bytes;
        }

        private static bool IsPrivateQaWorldListReadFailure(Exception error) =>
            error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
            error is ArgumentException || error is FormatException || error is OverflowException ||
            error is NotSupportedException || error is System.Security.SecurityException;
    }
}
#endif
