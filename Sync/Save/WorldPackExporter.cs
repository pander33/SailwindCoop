using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization.Formatters.Binary;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// 1-click converter between Sailwind's vanilla SaveContainer (single-player)
    /// and a standalone WorldServer directory (template.save + config + initial checkpoint).
    /// </summary>
    public static class WorldPackExporter
    {
        public static GenerationManifest ExportSaveToWorldDirectory(
            byte[] sourceSaveBytes,
            string targetWorldDir,
            string worldName = null,
            Guid ownerPlayerId = default(Guid))
            => ExportSaveToWorldDirectoryAtEpoch(sourceSaveBytes, targetWorldDir, worldName, ownerPlayerId, 1UL);

        internal static string PublishNewWorldPack(byte[] sourceSaveBytes, string preferredDestination, string worldName, Func<bool> canPublish) =>
            PublishNewWorldPackCore(sourceSaveBytes, preferredDestination, worldName, canPublish, null, null);

        internal static string PublishLiveWorldPack(byte[] sourceSaveBytes, string preferredDestination, string worldName, Func<bool> canPublish)
        {
            var groups = ClientPrefabScanner.Scan();
            var capabilities = DedicatedModCapabilities.CollectLocalCapabilities(null);
            var source = ReadTrustedLocalSave(sourceSaveBytes);
            var savedIds = (source.savedPrefabs ?? new List<SavePrefabData>()).Where(row => row != null).Select(row => row.prefabIndex).ToArray();
            string[] legacy = ModApi.ModApiRuntime.ImportedLegacyRequirements(savedIds, requireLive: true);
            return PublishVerifiedLiveWorldPack(sourceSaveBytes, preferredDestination, worldName, canPublish, groups, capabilities, legacy);
        }

        // Separate the verified live inventory handoff from the ordinary offline converter.
        // Only owners of actual serialized item IDs become requirements of the pack.
        internal static string PublishVerifiedLiveWorldPack(byte[] sourceSaveBytes, string preferredDestination, string worldName, Func<bool> canPublish,
            ClientPrefabGroup[] groups, ModCapabilityEntry[] capabilities, string[] legacyRequirements)
        {
            var source = ReadTrustedLocalSave(sourceSaveBytes);
            RequireImportPrefabs(source, groups, null);
            PrefabInventoryWire.Write(new LiteNetLib.Utils.NetDataWriter(), groups);
            var needed = new HashSet<int>((source.savedPrefabs ?? new List<SavePrefabData>()).Where(row => row != null)
                .Select(row => row.prefabIndex).Where(id => !VanillaItemCatalog.Items.ContainsKey(id)));
            var owners = new List<string>();
            // ImportedLegacyRequirements(requireLive: true) proved the exact
            // registered maps from the same saved IDs and live directory. Their
            // API owner GUID can differ from the loaded BepInEx plugin GUID.
            var maps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string spec in legacyRequirements ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(spec))
                    throw new InvalidDataException("Missing native item catalog requirement.");
                ServerModCompatCoordinator.ParseRequiredSpec(spec, out string guid, out string version);
                if (!ModIdHasher.IsValidModGuid(guid) || !NativeContentAdmission.ReadMapQualifier(version, out uint map, out _) ||
                    map == 0 || maps.ContainsKey(guid))
                    throw new InvalidDataException("Invalid native item catalog requirement for " + guid + ".");
                maps.Add(guid, spec);
            }
            foreach (var group in groups.Where(group => group.PrefabIndices.Any(id => needed.Contains(id))))
            {
                if (group.OwnerGuid.Length != 0 && !ServerModCompatCoordinator.IsNonRequirableClientExcludedGuid(group.OwnerGuid) &&
                    maps.TryGetValue(group.OwnerGuid, out string qualified))
                {
                    owners.Add(qualified);
                    maps.Remove(group.OwnerGuid);
                    continue;
                }
                var plugin = Array.Find(capabilities ?? Array.Empty<ModCapabilityEntry>(),
                    cap => cap != null && string.Equals(cap.Guid, group.OwnerGuid, StringComparison.OrdinalIgnoreCase));
                if (group.OwnerGuid.Length == 0 || plugin == null || string.IsNullOrWhiteSpace(plugin.Version) ||
                    ServerModCompatCoordinator.IsNonRequirableClientExcludedGuid(group.OwnerGuid))
                    throw new InvalidDataException("Cannot identify the installed item mod for prefab #" +
                        group.PrefabIndices.First(id => needed.Contains(id)) + ". Restore its item catalog before exporting.");
                owners.Add(plugin.Guid + "@" + plugin.Version);
            }
            if (maps.Count != 0)
                throw new InvalidDataException("The saved native item map does not match the live item catalog. Reload the exact item mods before exporting.");
            var usedGroups = groups.Where(group => group.PrefabIndices.Any(id => needed.Contains(id))).ToArray();
            return PublishNewWorldPackCore(sourceSaveBytes, preferredDestination, worldName, canPublish, usedGroups, owners.ToArray());
        }

        private static string PublishNewWorldPackCore(byte[] sourceSaveBytes, string preferredDestination, string worldName, Func<bool> canPublish,
            ClientPrefabGroup[] hostPrefabs, string[] packRequirements)
        {
            if (canPublish == null) throw new ArgumentNullException(nameof(canPublish));
            if (string.IsNullOrWhiteSpace(preferredDestination))
                throw new ArgumentException("World pack destination must not be empty.", nameof(preferredDestination));

            string preferred = Path.GetFullPath(preferredDestination).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string parent = Path.GetDirectoryName(preferred);
            string baseName = Path.GetFileName(preferred);
            if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(baseName))
                throw new ArgumentException("World pack destination must be a named subdirectory.", nameof(preferredDestination));
            string suffix = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N").Substring(0, 12);
            string stage = Path.Combine(parent, "." + baseName + "-staging-" + suffix);

            // Never replace an existing pack or read its config. A fresh identity
            // and epoch one are correct for each independently distributable world.
            SaveContainer trustedLocal = ReadTrustedLocalSave(sourceSaveBytes);
            GenerationManifest written = ExportSaveContainerToWorldDirectoryAtEpoch(
                trustedLocal, sourceSaveBytes, stage, worldName, Guid.Empty, 1UL, privateOwnerTransfer: true,
                hostPrefabs: hostPrefabs, packRequirements: packRequirements);
            string configPath = Path.Combine(stage, "server.config.json");
            if (!CheckpointWriter.TryLoadLatestValidReadOnly(stage, out WorldDatabase state, out _, out GenerationManifest read) ||
                read.Generation != 1 || read.Generation != written.Generation || state.WorldEpoch != 1UL ||
                !state.IsDurableCommandWorld || !VittlesNativeSave.ValidSoloFeatures(state,DedicatedWorldProfile.RequiredFeatures) ||
                !ServerConfig.TryLoadReadOnlyFromFile(configPath, out ServerConfig cfg, out _) ||
                !string.Equals(cfg.WorldId, state.WorldId, StringComparison.Ordinal) ||
                !string.Equals(CheckpointWriter.ComputeSha256Hex(File.ReadAllBytes(CheckpointWriter.TemplatePath(stage))),
                    read.TemplateSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Staged world pack could not be verified and was not published.");

            string destination = PathExists(preferred) ? Path.Combine(parent, baseName + "-" + suffix) : preferred;
            if (PathExists(Path.Combine(stage, "previous.manifest")) || PathExists(Path.Combine(stage, "previous.manifest.bak")))
                throw new InvalidDataException("A fresh pack cannot contain a prior checkpoint.");
            void Promote(string target)
            {
                if (!canPublish())
                {
                    CleanRefusedStage(parent, "." + baseName + "-staging-" + suffix, stage);
                    throw new InvalidDataException("The loaded Solo save changed. Reopen the menu to export it.");
                }
                AtomicSaveFile.MoveDirectory(stage, target);
            }
            try { Promote(destination); }
            catch (IOException) when (destination == preferred && PathExists(preferred))
            {
                // A concurrent export won the preferred name. Move only our
                // already verified directory into a different fresh destination.
                destination = Path.Combine(parent, baseName + "-" + suffix);
                Promote(destination);
            }
            return destination;
        }

        private static void CleanRefusedStage(string parent, string leaf, string stage)
        {
            // Cleanup is optional. If the private staging tree no longer has the
            // exact generated sibling path or contains any links, leave it parked.
            try
            {
                string expected = Path.GetFullPath(Path.Combine(parent, leaf));
                string absolute = Path.GetFullPath(stage);
                if (!string.Equals(absolute, expected, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(absolute))
                    return;

                var root = new DirectoryInfo(absolute);
                for (var dir = root; dir != null; dir = dir.Parent)
                    if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return;

                string prefix = absolute + Path.DirectorySeparatorChar;
                var directories = new Stack<DirectoryInfo>();
                directories.Push(root);
                while (directories.Count != 0)
                {
                    foreach (var entry in directories.Pop().EnumerateFileSystemInfos())
                    {
                        if (!Path.GetFullPath(entry.FullName).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                            (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                            return;
                        if (entry is DirectoryInfo child) directories.Push(child);
                    }
                }
                Directory.Delete(absolute, recursive: true);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                // Refusing publication is sufficient even when cleanup cannot be verified.
            }
        }

        private static bool PathExists(string path) => File.Exists(path) || Directory.Exists(path);

        private static void RequireFreshCheckpointTarget(string directory)
        {
            CheckpointWriter.RequireNoPendingReplacement(directory);
            foreach (string name in new[] { "current.manifest", "current.manifest.bak", "previous.manifest",
                "previous.manifest.bak", "template.save", "template.save.bak", CheckpointWriter.Pro6TemplateName })
                if (PathExists(Path.Combine(directory, name)))
                    throw new IOException("Destination already contains a world; select a fresh export directory.");
            foreach (string name in new[] { "generations", "operations" })
            {
                string path = Path.Combine(directory, name);
                if (File.Exists(path))
                    throw new IOException("Destination already contains a world artifact; select a fresh export directory.");
                if (!Directory.Exists(path)) continue;
                using (var files = Directory.EnumerateFileSystemEntries(path).GetEnumerator())
                    if (files.MoveNext())
                        throw new IOException("Destination already contains world data; select a fresh export directory.");
            }
        }

        internal static GenerationManifest ExportSaveToWorldDirectoryAtEpoch(
            byte[] sourceSaveBytes, string targetWorldDir, string worldName, Guid ownerPlayerId, ulong worldEpoch,
            ClientPrefabGroup[] hostPrefabs = null)
        {
            if (sourceSaveBytes == null || sourceSaveBytes.Length == 0)
                throw new ArgumentException("Source save bytes must not be empty.", nameof(sourceSaveBytes));
            if (string.IsNullOrWhiteSpace(targetWorldDir))
                throw new ArgumentException("Target world directory must not be empty.", nameof(targetWorldDir));

            SaveContainer source = ReadTrustedLocalSave(sourceSaveBytes);
            return ExportSaveContainerToWorldDirectoryAtEpoch(source, sourceSaveBytes, targetWorldDir, worldName, ownerPlayerId, worldEpoch, hostPrefabs: hostPrefabs);
        }

        // Share the existing converter parser for the same trusted local vanilla
        // slot bytes. Do not use this parser for network/bootstrap payloads.
        internal static SaveContainer ReadTrustedLocalSave(byte[] sourceSaveBytes)
        {
            if (sourceSaveBytes == null || sourceSaveBytes.Length == 0)
                throw new ArgumentException("Source save bytes must not be empty.", nameof(sourceSaveBytes));
            using (var ms = new MemoryStream(sourceSaveBytes, false))
                return new BinaryFormatter().Deserialize(ms) as SaveContainer
                    ?? throw new InvalidDataException("Local save did not contain a vanilla SaveContainer.");
        }

        public static GenerationManifest ExportSaveContainerToWorldDirectory(
            SaveContainer source,
            byte[] rawSourceBytes,
            string targetWorldDir,
            string worldName = null,
            Guid ownerPlayerId = default(Guid))
            => ExportSaveContainerToWorldDirectoryAtEpoch(source, rawSourceBytes, targetWorldDir, worldName, ownerPlayerId, 1UL);

        internal static GenerationManifest ExportSaveContainerToWorldDirectoryAtEpoch(
            SaveContainer source, byte[] rawSourceBytes, string targetWorldDir, string worldName, Guid ownerPlayerId, ulong worldEpoch,
            bool privateOwnerTransfer = false, ClientPrefabGroup[] hostPrefabs = null, string[] packRequirements = null)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (string.IsNullOrWhiteSpace(targetWorldDir))
                throw new ArgumentException("Target world directory must not be empty.", nameof(targetWorldDir));

            if (worldEpoch == 0UL) throw new ArgumentOutOfRangeException(nameof(worldEpoch));
            var fleet = ReadFleetLayout(source); // before creating a directory, lock or config
            RequireImportPrefabs(source, hostPrefabs, null);
            RequireFreshCheckpointTarget(targetWorldDir);
            using var cp = new CheckpointWriter(targetWorldDir);
            cp.AcquireWorldLock();
            RequireFreshCheckpointTarget(targetWorldDir);

            ServerConfig cfg = ServerConfig.LoadOrCreateGuarded(Path.Combine(targetWorldDir, "server.config.json"),
                out _, defaultWorldDirectory: ".", beforeWrite: candidate =>
                {
                    DedicatedWorldProfile.Preflight(targetWorldDir, candidate);
                    DedicatedGameplayPolicy.Apply(candidate);
                }, canonicalDedicated: true);
            DedicatedWorldProfile.RequireWorldId(cfg.WorldId);
            var db = ConvertTrustedSolo(source, rawSourceBytes, cfg.WorldId, ownerPlayerId, worldEpoch,
                fleet, privateOwnerTransfer, Guid.Empty, out byte[] neutralTemplate, () =>
                {
                    if (!string.IsNullOrWhiteSpace(worldName)) cfg.WorldName = worldName.Trim();
                    if (packRequirements != null) cfg.RequiredModGuids.AddRange(packRequirements);
                    cfg.Save(Path.Combine(targetWorldDir, "server.config.json"));
                });

            if (packRequirements != null && hostPrefabs.Length != 0)
            {
                var authority = new WorldPrefabAuthority(db, cfg, ItemCatalogService.Default, null, null, null);
                authority.SeedVerifiedPackCatalog(hostPrefabs);
                authority.Save();
            }

            // Preserve the established generic converter and its public behavior.
            cp.CreateFreshDurableCommandLayout(db.RequiredDurableFeatures);
            cp.EnsureTemplate(neutralTemplate);
            return cp.WriteCheckpoint(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
        }

        internal static GenerationManifest StageVerifiedPrivateSolo(SaveContainer trustedLocal, byte[] sourceBytes,
            string directory, Guid worldId, string worldName, EmbeddedLocalOwnerPin owner, Action reserveApprovedStage,
            out string configDigest)
        {
            return StageVerifiedPrivateSoloCore(trustedLocal, sourceBytes, directory, worldId, worldName, owner,
                reserveApprovedStage, null, catalogVerified: false, out configDigest);
        }

        internal static GenerationManifest StageVerifiedPrivateSoloWithCatalog(SaveContainer trustedLocal, byte[] sourceBytes,
            string directory, Guid worldId, string worldName, EmbeddedLocalOwnerPin owner, Action reserveApprovedStage,
            byte[] catalogBytes, out string configDigest)
        {
            return StageVerifiedPrivateSoloCore(trustedLocal, sourceBytes, directory, worldId, worldName, owner,
                reserveApprovedStage, catalogBytes, catalogVerified: true, out configDigest);
        }

        internal static GenerationManifest StageVerifiedHostThisGame(SaveContainer trustedLocal, byte[] sourceBytes,
            string directory, Guid worldId, string worldName, EmbeddedLocalOwnerPin owner, Action reserveApprovedStage,
            byte[] catalogBytes, HostThisGameSourcePose sourcePose, out string configDigest)
        {
            if (sourcePose == null) throw new ArgumentNullException(nameof(sourcePose));
            return StageVerifiedPrivateSoloCore(trustedLocal, sourceBytes, directory, worldId, worldName, owner,
                reserveApprovedStage, catalogBytes, catalogVerified: true, out configDigest, sourcePose);
        }

        private static GenerationManifest StageVerifiedPrivateSoloCore(SaveContainer trustedLocal, byte[] sourceBytes,
            string directory, Guid worldId, string worldName, EmbeddedLocalOwnerPin owner, Action reserveApprovedStage,
            byte[] catalogBytes, bool catalogVerified, out string configDigest, HostThisGameSourcePose sourcePose = null)
        {
            var catalog = catalogBytes == null ? null : WorldContentCatalog.Parse(catalogBytes, ItemCatalogService.Default);
            if (catalogVerified)
                WorldContentStarterBeltLedger.ValidateSoloContent(catalog, trustedLocal.modData,
                    trustedLocal.savedPrefabs?.Where(p => p != null).Select(p => p.prefabIndex));
            var fleet = ReadFleetLayout(trustedLocal, catalogVerified); // before reserving the private staging directory
            // The live Host This Game capture already proved each saved slot against the
            // owner's directory and bound that approval to the exact source digest.
            if (sourcePose == null) RequireImportPrefabs(trustedLocal, null, catalog, privateImport: true);
            var cfg = new ServerConfig
            {
                WorldId = worldId.ToString("N"), WorldDirectory = ".", WorldName = worldName,
                ImportOwnerPlayerId = owner.PlayerId, PauseWhenEmpty = true, BackupIntervalMinutes = 60,
            };
            DedicatedGameplayPolicy.Apply(cfg);
            var db = ConvertTrustedSolo(trustedLocal, sourceBytes, cfg.WorldId, Guid.Empty, 1UL,
                fleet, privateOwnerTransfer: true, intendedPrivateRecipient: owner.PlayerId, out byte[] neutralTemplate, sourcePose: sourcePose);
            sourcePose?.Home?.Seed(db, owner.PlayerId, trustedLocal);
            // Persist required ownership from the actual imported source, including the owner's carried items.
            if (trustedLocal.savedPrefabs != null && trustedLocal.savedPrefabs.Any(row => row != null && KemyNavigationWire.IsPrefab(row.prefabIndex)))
                cfg.RequiredModGuids.Add(KemyNavigationWire.Guid);
            if (trustedLocal.savedPrefabs != null)
                cfg.RequiredModGuids.AddRange(ModApi.ModApiRuntime.ImportedLegacyRequirements(trustedLocal.savedPrefabs
                    .Where(row => row != null).Select(row => row.prefabIndex), requireLive: false));
            EmbeddedWorldOrigin.RecordNew(db, owner.PlayerId, owner.PublicKey);
            // Plain file imports cannot establish which mod authored extraValue0. Host this
            // game has just run the qualified native save and holds those exact source bytes.
            if (sourcePose != null)
                SwapLureWal.SeedNativeHostedSlots(db, BetterFishingCompat.Ready && BetterFishingSwapLureClient.NativeSaveReturnQualified,
                    sourcePose.StockFishingHooks);
            if (catalogVerified)
            {
                RequireCatalogItemConservation(trustedLocal, db, catalog);
                WorldContentStarterBeltLedger.CaptureSoloEntitlements(db, owner.PlayerId, catalog, trustedLocal.modData);
            }
            var snapshot = db.CloneSnapshot();
            // The detached conversion may materialize additional sidecars.
            // Check their literal filenames before the controller can reserve
            // even an empty directory or emit its first durable fence.
            CheckpointWriter.RequireSoloImportPathBudget(directory, snapshot);
            reserveApprovedStage();
            return catalogVerified
                ? CheckpointWriter.WriteFreshSoloImportGenesisWithCatalog(directory, snapshot, cfg, neutralTemplate, catalogBytes, out configDigest)
                : CheckpointWriter.WriteFreshSoloImportGenesis(directory, snapshot, cfg, neutralTemplate, out configDigest);
        }

        // The general converter has legacy tolerances for malformed records, including silently
        // dropping colliding belt rows and allocating substitute instance IDs. Neither is safe for
        // an approved catalog item (or the native contents/containers brought along with it).
        // This runs while the conversion is still detached, before reserving any stage.
        private static void RequireCatalogItemConservation(SaveContainer source, WorldDatabase db, WorldContentCatalog catalog)
        {
            if (catalog == null || source.savedPrefabs == null) return;
            var rows = source.savedPrefabs.Where(row => row != null).ToArray();
            var content = rows.Where(row => catalog.Prefabs.ContainsKey(row.prefabIndex)).ToArray();
            if (content.Length == 0) return;
            var byId = rows.ToLookup(row => row.instanceId);
            var contents = rows.Where(row => row.crateId > 0).ToLookup(row => row.crateId);
            bool Belt(SavePrefabData row) => CoopProfile.IsPersonalBelt(row) && row.crateId <= 0;
            var beltSlots = rows.Where(Belt).ToLookup(row => row.inventorySlot);
            var vessels = db.Vessels.Values.Where(vessel => vessel != null).ToLookup(vessel => vessel.PrefabIndex);
            var affected = new HashSet<SavePrefabData>();
            var pending = new Queue<SavePrefabData>(content);
            // 1: on the current ancestry walk, 2: already verified all the way to
            // the root. Reusing verified tails keeps large nested imports linear.
            var ancestry = new Dictionary<int, byte>();
            var path = new List<int>();
            void Require(bool valid, string reason)
            {
                if (!valid) throw new InvalidDataException("World Content item conservation failed: " + reason + ".");
            }
            bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

            while (pending.Count != 0)
            {
                SavePrefabData row = pending.Dequeue();
                if (!affected.Add(row)) continue;
                string itemName = "native item " + row.instanceId;
                Require(row.instanceId > 0 && byId[row.instanceId].Count() == 1, itemName + " has an ambiguous instance ID");
                bool isBelt = Belt(row);
                Require(row.inventorySlot >= -1 && (row.inventorySlot < 0 || row.inventorySlot >= 100 || isBelt) &&
                    (!isBelt || row.inventorySlot < 5 && beltSlots[row.inventorySlot].Count() == 1),
                    itemName + " has an invalid, occupied or contradictory belt slot");
                float rotationNorm = row.rotation.x * row.rotation.x + row.rotation.y * row.rotation.y +
                    row.rotation.z * row.rotation.z + row.rotation.w * row.rotation.w;
                Require(Finite(row.itemHealth) && Finite(row.itemAmount) && Finite(row.extraValue0) &&
                    Finite(row.extraValue1) && Finite(row.extraValue2) && Finite(row.extraValue3) && Finite(row.extraValue4) &&
                    Finite(row.position.x) && Finite(row.position.y) && Finite(row.position.z) &&
                    Finite(row.rotation.x) && Finite(row.rotation.y) && Finite(row.rotation.z) && Finite(row.rotation.w) &&
                    Finite(rotationNorm),
                    itemName + " has non-finite save values or an unrepresentable rotation norm");
                Require(row.chartData == null, itemName + " has chart data not representable by the catalog transfer");
                // Follow the entire connected container component. A lost ancestor or child would
                // change the imported item's custody even if its own prefab and ID were unchanged.
                if (row.crateId > 0)
                {
                    Require(byId[row.crateId].Count() == 1, itemName + " has an absent or ambiguous container");
                    pending.Enqueue(byId[row.crateId].First());
                }
                foreach (var child in contents[row.instanceId]) pending.Enqueue(child);

                path.Clear();
                for (int id = row.instanceId; id > 0;)
                {
                    if (ancestry.TryGetValue(id, out byte state))
                    {
                        Require(state == 2, itemName + " has a cyclic container chain");
                        break;
                    }
                    Require(byId[id].Count() == 1, itemName + " has an absent or ambiguous container chain");
                    ancestry.Add(id, 1);
                    path.Add(id);
                    id = byId[id].First().crateId;
                }
                foreach (int id in path) ancestry[id] = 2;

                Require(db.Items.TryGetValue((uint)row.instanceId, out var item) && item != null &&
                    item.PrefabIndex == row.prefabIndex, itemName + " was discarded or renumbered");
                bool inCrate = !isBelt && row.crateId > 0;
                var matchingVessels = vessels[row.itemParentObject];
                bool onDeck = !isBelt && row.itemParentObject > 0 && matchingVessels.Any();
                Require(!onDeck || matchingVessels.Count() == 1, itemName + " has an ambiguous vessel");
                var vessel = onDeck ? matchingVessels.First() : null;
                ItemPlacementKind placement = isBelt ? ItemPlacementKind.PlayerBelt :
                    inCrate ? ItemPlacementKind.Container : onDeck ? ItemPlacementKind.VesselDeck : ItemPlacementKind.WorldShore;
                string sceneKey = isBelt ? "" : VanillaSaveImporter.EncodeItemMetadataKey(
                    !onDeck && row.itemParentObject > 0 ? row.itemParentObject : 0, row.inventorySlot >= 100 ? row.inventorySlot : -1);
                byte slot = row.inventorySlot >= 0 && row.inventorySlot <= byte.MaxValue ? (byte)row.inventorySlot : (byte)0;
                Require(item.Placement == placement && item.VesselId == (vessel?.VesselId ?? Guid.Empty) &&
                    item.ParentItemId == (inCrate ? (uint)row.crateId : 0u) && item.SlotKey == slot &&
                    item.SceneKey == sceneKey && item.HolderPlayerId == Guid.Empty,
                    itemName + " lost its belt slot or container/scene placement");

                var expectedRot = WorldPortCatalog.NormalizeOrIdentity(row.rotation);
                if (onDeck) expectedRot = WorldPortCatalog.NormalizeOrIdentity(WorldPortCatalog.InverseOrIdentity(vessel.Rot) * expectedRot);
                var rotation = item.LocalRot;
                Require(item.LocalPos.x == row.position.x && item.LocalPos.y == row.position.y && item.LocalPos.z == row.position.z &&
                    rotation.x == expectedRot.x && rotation.y == expectedRot.y && rotation.z == expectedRot.z && rotation.w == expectedRot.w &&
                    item.Health == row.itemHealth && item.Amount == row.itemAmount && item.Nailed == row.isNailed &&
                    item.IsSold == row.isSold && item.DaysInStorage == row.daysInStorage && item.MissionIndex == row.itemMissionIndex &&
                    item.ExtraValues != null && item.ExtraValues.SequenceEqual(new[]
                    { row.extraValue0, row.extraValue1, row.extraValue2, row.extraValue3, row.extraValue4 }),
                    itemName + " changed its saved values");
            }
            Require(db.Items.Values.Count(item => item != null && catalog.Prefabs.ContainsKey(item.PrefabIndex)) == content.Length,
                "catalog item count changed");
        }

        private static void RequireImportPrefabs(SaveContainer source, ClientPrefabGroup[] hostPrefabs,
            WorldContentCatalog catalog, bool privateImport = false)
        {
            if (source.savedPrefabs == null) return;
            var live = new HashSet<int>();
            foreach (var group in hostPrefabs ?? Array.Empty<ClientPrefabGroup>())
                foreach (ushort id in group.PrefabIndices) live.Add(id);
            foreach (var row in source.savedPrefabs)
            {
                if (row == null) continue;
                int id = row.prefabIndex;
                if (VanillaItemCatalog.Items.ContainsKey(id) || live.Contains(id) || catalog?.Prefabs.ContainsKey(id) == true) continue;
                // Private imports persist the matching map requirements below.
                if (privateImport && (KemyNavigationWire.IsPrefab(id) || SharedPrefabRegistry.ImportedLegacyMaps(new[] { id }).Any())) continue;
                throw new InvalidDataException("Unknown item prefab #" + id + ". Host this save with its item mods installed.");
            }
        }

        private static VanillaSaveImporter.FleetLayout ReadFleetLayout(SaveContainer source, bool catalogVerified = false)
        {
            if (!catalogVerified)
            {
                string starterError = WorldContentStarterBeltLedger.SoloImportError(source.modData,
                    source.savedPrefabs?.Where(p => p != null).Select(p => p.prefabIndex));
                if (starterError != null) throw new InvalidDataException(starterError);
            }
            var fleet = ReadFleet(source);
            for (int i = 0; i < fleet.Owned.Length; i++)
            {
                if (!fleet.Owned[i]) continue;
                SaveObjectData row = source.savedObjects[i];
                var rig = row.customization;
                string sidecar = null;
                source.modData?.TryGetValue("SEboatSails." + row.sceneIndex, out sidecar);
                string problem = WorldDatabase.VesselRigProblem(row.sceneIndex, rig?.partActiveOptions?.Count ?? 0,
                    rig?.customColors?.Length ?? 0, rig?.sails?.Count ?? 0, sidecar);
                if (problem != null) throw new InvalidDataException(problem);
                if (rig?.sails != null && rig.sails.Exists(s => s == null))
                    throw new InvalidDataException("Ship #" + row.sceneIndex + " has an unreadable sail; no world was imported.");
                if (rig == null && !string.IsNullOrEmpty(sidecar))
                    throw new InvalidDataException("Ship #" + row.sceneIndex + " has mod rig metadata without native customization; no world was imported.");
            }
            if (fleet.Warning != null) Plugin.Logger?.LogWarning("[WorldPack] " + fleet.Warning);
            return fleet;
        }

        internal static VanillaSaveImporter.FleetLayout ReadFleet(SaveContainer source)
        {
            VanillaSaveImporter.ReadFleet(source.savedObjects,
                o => new VanillaSaveImporter.FleetScene(o.sceneIndex, o.position, o.extraSetting, o.customization != null,
                    VanillaSaveImporter.HasTexture(o.texture, o.textures), o.extraValue, o.extraValue1), source.savedPrefabs,
                p => p.crateId <= 0 && (p.inventorySlot < 0 || p.inventorySlot >= 100) ? p.itemParentObject : 0, out var fleet, LiveFleetSlots.Current);
            return fleet;
        }

        private static WorldDatabase ConvertTrustedSolo(SaveContainer source, byte[] rawSourceBytes, string worldId,
            Guid ownerPlayerId, ulong worldEpoch, VanillaSaveImporter.FleetLayout fleet, bool privateOwnerTransfer, Guid intendedPrivateRecipient,
            out byte[] neutralTemplate, Action afterTemplate = null, HostThisGameSourcePose sourcePose = null)
        {
            var db = WorldDatabase.CreateDefault(worldId);
            db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
            db.WorldEpoch = worldEpoch;
            db.GameDay = Math.Max(1, source.day);
            VanillaExportState.CaptureCurrencyRates(db, source.currencyRates);
            VanillaExportState.CaptureModData(db, source.modData);
            var nativePrefabIds = new Dictionary<uint,int>();
            if (source.savedPrefabs != null)
                foreach (var row in source.savedPrefabs)
                    if (row != null && row.instanceId > 0 && row.prefabIndex > 0 && row.crateId <= 0 && !CoopProfile.IsPersonalBelt(row))
                        nativePrefabIds[(uint)row.instanceId]=row.prefabIndex;
            HammockSaveLedger.SeedForSolo(db,HangingHammocksCompat.NativeSavePrefix,source.modData,nativePrefabIds);
            neutralTemplate = BuildNeutralTemplateBytes(rawSourceBytes, source, intendedPrivateRecipient != Guid.Empty);
            afterTemplate?.Invoke();
            db.IsNewWorld = false;
            db.StartRegion = (source.currentCurrency >= 0 && source.currentCurrency <= 2) ? source.currentCurrency : 0;
            db.TimeOfDay = (float.IsNaN(source.time) || float.IsInfinity(source.time) || source.time < 0f) ? 10.0f : (source.time % 24f);
            WorldServerHost.SeedForageIntoEphemeralSidecar(db, source.itemSpawnerCooldowns);
            db.Vessels.Clear();
            db.VesselByBoatIndex.Clear();
            db.Items.Clear();

            var boatByScene = new Dictionary<int, Guid>();
            bool hasPlayerObject = false;
            UnityEngine.Vector3 sourcePlayerPos = UnityEngine.Vector3.zero;
            UnityEngine.Quaternion sourcePlayerRot = UnityEngine.Quaternion.identity;
            if (source.savedObjects != null)
            {
                for (int i = 0; i < source.savedObjects.Count; i++)
                {
                    SaveObjectData obj = source.savedObjects[i];
                    if (obj == null) continue;
                    if (obj.sceneIndex == 0)
                    {
                        hasPlayerObject = true;
                        sourcePlayerPos = obj.position;
                        sourcePlayerRot = obj.rotation;
                        if (!privateOwnerTransfer)
                        {
                            db.DefaultSpawnPos = sourcePlayerPos;
                            db.DefaultSpawnRot = sourcePlayerRot;
                        }
                    }
                }

                var reservedBoatIndices = new HashSet<ushort>();
                // A duplicate must not take the slot of an unowned hull or a saved attachment.
                for (int i = 0; i < source.savedObjects.Count; i++)
                {
                    SaveObjectData obj = source.savedObjects[i];
                    if (obj != null && obj.sceneIndex > 0 && obj.sceneIndex < ushort.MaxValue)
                        reservedBoatIndices.Add((ushort)obj.sceneIndex);
                }

                var assignedDirect = new HashSet<ushort>();
                for (int i = 0; i < source.savedObjects.Count; i++)
                {
                    SaveObjectData obj = source.savedObjects[i];
                    if (!fleet.Owned[i]) continue;

                    ushort boatIdx;
                    if (assignedDirect.Add((ushort)obj.sceneIndex))
                    {
                        boatIdx = (ushort)obj.sceneIndex;
                    }
                    else
                    {
                        boatIdx = db.AllocateBoatIndex(reservedBoatIndices);
                        if (boatIdx == 0) throw new InvalidOperationException("Exhausted boat indices while exporting save world.");
                    }

                    if (boatIdx >= db.NextBoatIndex)
                        db.NextBoatIndex = (ushort)Math.Min(ushort.MaxValue - 1, boatIdx + 1);
                    NetSailConfiguration[] sails = ExtractSailsArray(obj.customization);
                    string modRig = "";
                    if (source.modData != null && source.modData.TryGetValue("SEboatSails." + obj.sceneIndex, out string mr) && !string.IsNullOrEmpty(mr))
                        modRig = mr;
                    bool hasCustomRig = obj.customization != null && (sails.Length > 0 || !string.IsNullOrEmpty(modRig));
                    var vessel = new VesselRecord
                    {
                        VesselId = Guid.NewGuid(),
                        BoatIndex = boatIdx,
                        Generation = 1,
                        PrefabIndex = obj.sceneIndex,
                        RealPos = obj.position,
                        Rot = obj.rotation,
                        WaterLevel = obj.extraValue,
                        HullDamage = obj.extraValue1,
                        Oakum = obj.extraValue2,
                        PartLayout = obj.customization != null && obj.customization.partActiveOptions != null
                            ? obj.customization.partActiveOptions.ToArray()
                            : Array.Empty<int>(),
                        HullColors = obj.customization != null && obj.customization.customColors != null
                            ? (int[])obj.customization.customColors.Clone()
                            : Array.Empty<int>(),
                        HasCustomRig = hasCustomRig,
                        Sails = hasCustomRig ? sails : Array.Empty<NetSailConfiguration>(),
                        ModRig = hasCustomRig ? modRig : "",
                        SimState = VesselSimState.Parked,
                    };
                    db.Vessels[vessel.VesselId] = vessel;
                    db.VesselByBoatIndex[boatIdx] = vessel.VesselId;
                    if (!boatByScene.ContainsKey(obj.sceneIndex))
                        boatByScene[obj.sceneIndex] = vessel.VesselId;
                }
            }

            if (!privateOwnerTransfer && source.playerCurrency != null)
                Array.Copy(source.playerCurrency, db.ImportedPlayerCurrency, Math.Min(db.ImportedPlayerCurrency.Length, source.playerCurrency.Length));
            db.ImportedCurrencyClaimed = privateOwnerTransfer || ownerPlayerId != Guid.Empty;
            if (privateOwnerTransfer)
            {
                // Spawn newcomers at the regional starter dock, not the source profile's position.
                var starter = WorldDatabase.CreateStarterWorld(db.WorldId, db.StartRegion);
                db.DefaultSpawnPos = starter.DefaultSpawnPos;
                db.DefaultSpawnRot = starter.DefaultSpawnRot;
            }

            PlayerRecord ownerRecord = ownerPlayerId != Guid.Empty ? db.GetOrCreatePlayer(ownerPlayerId, "", "") : null;
            var ownerState = ownerRecord ?? new PlayerRecord { PlayerId = intendedPrivateRecipient };
            if (source.playerCurrency != null)
                Array.Copy(source.playerCurrency, ownerState.Currencies, Math.Min(ownerState.Currencies.Length, source.playerCurrency.Length));
            ownerState.CurrentCurrency = Math.Max(0, Math.Min(ownerState.Currencies.Length - 1, source.currentCurrency));
            if (source.playerReputation != null)
                Array.Copy(source.playerReputation, ownerState.Reputation, Math.Min(ownerState.Reputation.Length, source.playerReputation.Length));
            ownerState.Food = VanillaOwnerImport.FiniteOr(source.food, 100f);
            ownerState.FoodDebt = source.foodDebt > 0f || (sourcePose != null && source.foodDebt == 0f) ? VanillaOwnerImport.FiniteOr(source.foodDebt, 100f) : 100f;
            ownerState.Water = VanillaOwnerImport.FiniteOr(source.water, 100f);
            ownerState.Sleep = VanillaOwnerImport.FiniteOr(source.sleep, 100f);
            ownerState.SleepDebt = source.sleepDebt > 0f || (sourcePose != null && source.sleepDebt == 0f) ? VanillaOwnerImport.FiniteOr(source.sleepDebt, 100f) : 100f;
            ownerState.Vitamins = source.vitamins > 0f || (sourcePose != null && source.vitamins == 0f) ? VanillaOwnerImport.FiniteOr(source.vitamins, 100f) : 100f;
            ownerState.Protein = source.protein > 0f || (sourcePose != null && source.protein == 0f) ? VanillaOwnerImport.FiniteOr(source.protein, 100f) : 100f;
            ownerState.Alcohol = VanillaOwnerImport.FiniteOr(source.alcohol, 0f);
            ownerState.Tobacco = VanillaOwnerImport.FiniteOr(source.tobaccoWhite, 0f);
            ownerState.TobaccoGreen = VanillaOwnerImport.FiniteOr(source.tobaccoGreen, 0f);
            ownerState.TobaccoBlack = VanillaOwnerImport.FiniteOr(source.tobaccoBlack, 0f);
            ownerState.TobaccoBrown = VanillaOwnerImport.FiniteOr(source.tobaccoBrown, 0f);
            ownerState.LastVisitedPort = (source.lastVisitedPort >= -1 && source.lastVisitedPort <= short.MaxValue)
                ? (short)source.lastVisitedPort : (short)-1;
            var ownerJournal = ReadSavedMissions(source.savedMissions);
            if (hasPlayerObject)
            {
                ownerState.SupportPos = sourcePlayerPos;
                ownerState.SupportRot = sourcePlayerRot;
            }
            if (ownerRecord != null)
            {
                ownerRecord.HasCompletedInitialSpawn = true;
                if (db.Crews.TryGetValue(ownerRecord.CrewId, out CrewRecord ownerCrew))
                {
                    ownerCrew.UseSharedTreasury = false;
                    ownerCrew.StarterGrantClaimed = true;
                    ownerCrew.SavedMissions = ownerJournal;
                    foreach (var v in db.Vessels.Values)
                    {
                        v.OwnerCrewId = ownerCrew.CrewId;
                        if (v.OriginalOwnerPlayerId == Guid.Empty)
                            v.OriginalOwnerPlayerId = ownerPlayerId;
                        if (!ownerCrew.OwnedVesselIds.Contains(v.VesselId))
                            ownerCrew.OwnedVesselIds.Add(v.VesselId);
                    }
                }
            }
            var pendingAssetCrew = privateOwnerTransfer ? new CrewRecord
            {
                CrewId = Guid.NewGuid(), Name = "Pending import", JoinPolicy = CrewJoinPolicy.InviteOnly, IsExplicitTeam = true,
            } : null;
            if (pendingAssetCrew != null)
            {
                db.Crews.Add(pendingAssetCrew.CrewId, pendingAssetCrew);
                foreach (var vessel in db.Vessels.Values)
                {
                    vessel.OwnerCrewId = pendingAssetCrew.CrewId;
                    vessel.OriginalOwnerPlayerId = pendingAssetCrew.CrewId;
                    vessel.PrivateControls = true;
                    pendingAssetCrew.OwnedVesselIds.Add(vessel.VesselId);
                }
            }
            db.PersistSpawnSidecar();

            if (source.savedObjects != null)
            {
                Guid importedHouseCrewId = ownerRecord?.CrewId ?? pendingAssetCrew?.CrewId ?? Guid.Empty;
                bool importedAnyHouse = false;
                for (int i = 0; i < source.savedObjects.Count; i++)
                {
                    SaveObjectData obj = source.savedObjects[i];
                    if (!fleet.Houses[i]) continue;
                    ushort houseIdx = (ushort)obj.sceneIndex;
                    if (importedHouseCrewId == Guid.Empty)
                        importedHouseCrewId = db.GetOrCreateGlobalSingleCrew().CrewId;
                    db.OwnedHouses[houseIdx] = importedHouseCrewId;
                    if (ownerPlayerId != Guid.Empty)
                        db.OwnedHouseOriginalBuyers[houseIdx] = ownerPlayerId;
                    importedAnyHouse = true;
                }
                if (importedAnyHouse || db.OwnedHouses.Count > 0)
                    db.PersistHousesSidecar();

                fleet.ApplyAttachments(db, boatByScene);
            }

            if (source.savedPrefabs != null)
            {
                for (int i = 0; i < source.savedPrefabs.Count; i++)
                {
                    SavePrefabData sp = source.savedPrefabs[i];
                    if (sp == null) continue;
                    uint itemId = sp.instanceId > 0 && !db.Items.ContainsKey((uint)sp.instanceId)
                        ? (uint)sp.instanceId
                        : db.AllocateItemId();
                    if (itemId >= db.NextItemId) db.NextItemId = itemId + 1u;

                    bool isBelt = CoopProfile.IsPersonalBelt(sp) && sp.crateId <= 0;
                    if (isBelt && (sp.inventorySlot >= ownerState.BeltItemIds.Length ||
                                   ownerState.BeltItemIds[sp.inventorySlot] != 0))
                        continue;
                    Guid deckVesselId = Guid.Empty;
                    bool onDeck = !isBelt && sp.itemParentObject > 0 && boatByScene.TryGetValue(sp.itemParentObject, out deckVesselId);
                    bool inCrate = !isBelt && sp.crateId > 0;
                    ItemPlacementKind placement = isBelt
                        ? ItemPlacementKind.PlayerBelt
                        : (inCrate ? ItemPlacementKind.Container : (onDeck ? ItemPlacementKind.VesselDeck : ItemPlacementKind.WorldShore));

                    byte slotKey = sp.inventorySlot >= 0 && sp.inventorySlot <= 255 ? (byte)sp.inventorySlot : (byte)0;
                    if (isBelt) ownerState.BeltItemIds[slotKey] = itemId;

                    string sceneKey = isBelt
                        ? ""
                        : VanillaSaveImporter.EncodeItemMetadataKey(
                            nonBoatParent: (!onDeck && sp.itemParentObject > 0) ? sp.itemParentObject : 0,
                            nonBeltSlot: sp.inventorySlot >= 100 ? sp.inventorySlot : -1);

                    // SavePrefabData stores boat-attached position in body-local space, while
                    // rotation is world-space at save time. Convert to canonical body-local rotation.
                    UnityEngine.Quaternion storedRot = WorldPortCatalog.NormalizeOrIdentity(sp.rotation);
                    if (!isBelt && onDeck && db.Vessels.TryGetValue(deckVesselId, out VesselRecord deckVr) && deckVr != null)
                    {
                        UnityEngine.Quaternion invVesselRot = WorldPortCatalog.InverseOrIdentity(deckVr.Rot);
                        storedRot = WorldPortCatalog.NormalizeOrIdentity(invVesselRot * storedRot);
                    }

                    db.Items[itemId] = new ItemRecord
                    {
                        ItemId = itemId,
                        PrefabIndex = sp.prefabIndex,
                        MissionIndex = sp.itemMissionIndex,
                        IsSold = sp.isSold,
                        DaysInStorage = sp.daysInStorage,
                        AccessMode = sp.itemMissionIndex >= 0 && ownerPlayerId != Guid.Empty ? ItemAccessMode.Personal : ItemAccessMode.Public,
                        OwnerPlayerId = sp.itemMissionIndex >= 0 ? ownerPlayerId : Guid.Empty,
                        Placement = placement,
                        VesselId = onDeck ? deckVesselId : Guid.Empty,
                        ParentItemId = inCrate ? (uint)sp.crateId : 0u,
                        HolderPlayerId = isBelt ? ownerPlayerId : Guid.Empty,
                        SlotKey = slotKey,
                        SceneKey = sceneKey,
                        LocalPos = sp.position,
                        LocalRot = storedRot,
                        Nailed = sp.isNailed,
                        Health = sp.itemHealth,
                        Amount = sp.itemAmount,
                        ExtraValues = new[] { sp.extraValue0, sp.extraValue1, sp.extraValue2, sp.extraValue3, sp.extraValue4 },
                        LastConfirmedKind = onDeck ? SupportAnchorKind.Vessel : SupportAnchorKind.Shore,
                        LastConfirmedVesselId = onDeck ? deckVesselId : Guid.Empty,
                        LastConfirmedSceneKey = sceneKey,
                        LastConfirmedPos = sp.position,
                        LastConfirmedRot = storedRot,
                    };
                }
            }

            if (sourcePose != null)
            {
                if (!privateOwnerTransfer || intendedPrivateRecipient == Guid.Empty || ownerRecord != null)
                    throw new InvalidDataException("A host resume requires a fresh, private recipient-bound world.");
                sourcePose.Apply(db, ownerState, HostThisGameFlow.Digest(rawSourceBytes));
            }
            if (ownerRecord == null)
                VanillaOwnerImport.Capture(db, ownerState, ownerJournal, privateWallet: privateOwnerTransfer,
                    pendingAssetCrewId: pendingAssetCrew?.CrewId ?? Guid.Empty,
                    openOwner: privateOwnerTransfer && intendedPrivateRecipient == Guid.Empty, hostResume: sourcePose != null);
            VittlesNativeSave.Seed(db,source.modData,VittlesNativeSave.Index(source.savedPrefabs?.Where(p=>p!=null)
                .Select(p=>new KeyValuePair<int,int>(p.instanceId,p.prefabIndex))??Enumerable.Empty<KeyValuePair<int,int>>()));
            return db;
        }

        private static List<MissionEntry> ReadSavedMissions(SaveMissionData[] missions)
        {
            var result = new List<MissionEntry>(5);
            if (missions == null) return result;
            for (int slot = 0; slot < missions.Length && slot < 5; slot++)
            {
                SaveMissionData mission = missions[slot];
                if (mission == null) continue;
                result.Add(new MissionEntry
                {
                    MissionIndex = (byte)slot,
                    OriginPort = mission.originPort,
                    DestinationPort = mission.destinationPort,
                    GoodPrefabIndex = mission.goodPrefabIndex,
                    GoodCount = mission.goodCount,
                    TotalPrice = mission.totalPrice,
                    InsuranceLevel = VanillaOwnerImport.FiniteOr(mission.insuranceLevel, 0f),
                    Distance = VanillaOwnerImport.FiniteOr(mission.distance, 0f),
                    DeliveredGoods = mission.deliveredGoods,
                    DueDay = mission.dueDay,
                });
            }
            return result;
        }

        private static NetSailConfiguration[] ExtractSailsArray(SaveBoatCustomizationData customization)
        {
            if (customization == null || customization.sails == null || customization.sails.Count == 0)
                return Array.Empty<NetSailConfiguration>();

            int count = customization.sails.Count; // checked by ReadFleetLayout before publication
            var list = new List<NetSailConfiguration>(count);
            for (int i = 0; i < count; i++)
            {
                SaveSailData s = customization.sails[i];
                if (s == null) continue;
                list.Add(new NetSailConfiguration
                {
                    Prefab = s.prefabIndex,
                    Mast = s.mastIndex,
                    Height = s.installHeight,
                    MinAngle = s.minAngle,
                    MaxAngle = s.maxAngle,
                    Health = s.health,
                    Color = s.sailColor,
                    ScaleY = s.scaleY,
                    ScaleZ = s.scaleZ,
                });
            }
            return list.Count > 0 ? list.ToArray() : Array.Empty<NetSailConfiguration>();
        }

        public static void ExportWorldDirectoryToSave(string sourceWorldDir, string outputSavePath)
        {
            // Kept for binary compatibility; this former path repaired the source WAL
            // and picked an arbitrary player's private inventory. Do neither.
            throw new NotSupportedException(
                "Direct world-directory to vanilla save conversion is not supported. Use an Embedded owner's Sync World to Save or the headless --export-transfer world-only handoff.");
        }

        public static string ExportDatabaseToSave(
            WorldDatabase db,
            string targetSavePath = null,
            byte[] templateBytes = null,
            Guid playerId = default(Guid),
            bool preserveBackup = false,
            LiveSceneExportOverlay liveOverlay = null)
        {
            using (var staged = StageDatabaseToSave(db, targetSavePath, templateBytes, playerId, preserveBackup, liveOverlay))
            {
                staged.Publish();
                return staged.TargetPath;
            }
        }

        internal static AtomicSaveFile.PreparedSlot StageDatabaseToSave(WorldDatabase db, string targetSavePath,
            byte[] templateBytes, Guid playerId, bool preserveBackup, LiveSceneExportOverlay liveOverlay)
        {
            if (db == null)
                throw new ArgumentNullException(nameof(db));

            // Reject before resolving a default slot, allocating a staging file,
            // or loading/overwriting the target's private bytes.
            OwnerExportView.RequireSoloExportable(db);
            EconomyEngine.RequireNativeCreditExportable(db, db.Players.ContainsKey(playerId) ? playerId : Guid.Empty, projected: false);
            if ((db.RequiredDurableFeatures & DurableWorldFeatures.SwapLureV1) != 0)
                throw new InvalidDataException("Native Solo export cannot preserve the atomic lure slot and receipt history; use a full WorldPack.");
            return AtomicSaveFile.PreparedSlot.Stage(ResolveTargetSavePath(targetSavePath),
                keepPersonalBytes: playerId != Guid.Empty, preservePersonalBytes =>
                    SynthesizeSaveBytesFromDatabase(db, templateBytes, playerId, preservePersonalBytes, liveOverlay),
                preserveBackup);
        }

        // The owner's own save after hosting. The caller made the view once and also verifies and records it.
        // Used lure and crate-seal operations do not refuse here, or such a host could never save and stop. The
        // hosted world keeps their receipts; the native save records the fitted lure type, not its separate item scalars.
        internal static byte[] BuildHostedSave(OwnerExportView view, Guid owner, byte[] templateBytes, byte[] currentSlot,
            LiveSceneExportOverlay liveOverlay)
        {
            WorldDatabase db = view.Database;
            view.RequireHostedExportable();
            if (!db.Players.TryGetValue(owner, out PlayerRecord player))
                throw new InvalidDataException("The hosted world has no record of its owner.");
            db.Crews.TryGetValue(player.CrewId, out CrewRecord crew);
            JoinBootstrapData bootstrap = db.CreateSoloExportProjection(owner);
            return ClientBootstrapSynthesizer.SynthesizeSaveBytesForExportFromDatabase(templateBytes, bootstrap,
                currentSlot, liveOverlay, VanillaExportState.ReadModData(db), db.CurrencyRates,
                VanillaExportState.HasImportedCurrencyRates(db), crew?.SavedMissions ?? new List<MissionEntry>(),
                ServerModCompatCoordinator.ReadVanillaMarketForExport(db), hostedOwner: true, climate: ClimateSaveBaseline.ForExport(db), managedSave: db, hostedView: view);
        }

        internal static byte[] BuildHostedSaveWithCatalog(OwnerExportView view, Guid owner, byte[] templateBytes, byte[] currentSlot,
            LiveSceneExportOverlay liveOverlay, WorldContentCatalog catalog)
        {
            byte[] bytes = BuildHostedSave(view, owner, templateBytes, currentSlot, liveOverlay);
            if (catalog == null)
            {
                if (view.Database.Sidecars.ContainsKey(WorldContentCatalog.PinKey))
                    throw new InvalidDataException("The hosted World Content catalog is missing. Your save was not overwritten.");
                return bytes;
            }
            var native = ReadTrustedLocalSave(bytes);
            if (native.modData == null) native.modData = new Dictionary<string, string>(StringComparer.Ordinal);
            WorldContentStarterBeltLedger.StampSoloExport(view.Database, owner, catalog, native.modData,
                native.savedPrefabs?.Where(p => p != null).Select(p => p.prefabIndex));
            using (var stream = new MemoryStream(bytes.Length))
            {
                new BinaryFormatter().Serialize(stream, native);
                return stream.ToArray();
            }
        }

        private static byte[] SynthesizeSaveBytesFromDatabase(
            WorldDatabase db,
            byte[] templateBytes,
            Guid targetPlayerId,
            byte[] preservePersonalBytes = null,
            LiveSceneExportOverlay liveOverlay = null)
        {
            OwnerExportView.RequireSoloExportable(db);
            EconomyEngine.RequireNativeCreditExportable(db, db.Players.ContainsKey(targetPlayerId) ? targetPlayerId : Guid.Empty, projected: false);
            if ((db.RequiredDurableFeatures & DurableWorldFeatures.SealCrateV1) != 0)
                throw new InvalidDataException("Native Solo export cannot preserve atomic seal receipts; use a full WorldPack.");
            Guid player = targetPlayerId;
            if (player == Guid.Empty || !db.Players.ContainsKey(player))
            {
                player = Guid.Empty;
                foreach (Guid pid in db.Players.Keys)
                {
                    player = pid;
                    break;
                }
            }

            WorldDatabase exportDb = targetPlayerId != Guid.Empty && db.Players.ContainsKey(targetPlayerId)
                ? OwnerExportView.Create(db, targetPlayerId).Database
                : db;

            JoinBootstrapData bootstrap = exportDb.CreateSoloExportProjection(player);
            List<MissionEntry> journal = null;
            if (bootstrap.Player != null && exportDb.Crews.TryGetValue(bootstrap.Player.CrewId, out CrewRecord crew) &&
                crew.SavedMissions != null && crew.SavedMissions.Count > 0)
                journal = crew.SavedMissions;
            return ClientBootstrapSynthesizer.SynthesizeSaveBytesForExportFromDatabase(templateBytes, bootstrap,
                preservePersonalBytes, liveOverlay, VanillaExportState.ReadModData(exportDb), exportDb.CurrencyRates,
                VanillaExportState.HasImportedCurrencyRates(exportDb), journal,
                ServerModCompatCoordinator.ReadVanillaMarketForExport(exportDb), climate: ClimateSaveBaseline.ForExport(exportDb), managedSave: exportDb);
        }

        private static string ResolveTargetSavePath(string targetSavePath)
        {
            if (!string.IsNullOrWhiteSpace(targetSavePath))
            {
                string full = Path.GetFullPath(targetSavePath.Trim());
                if (string.IsNullOrEmpty(Path.GetFileName(full)))
                    throw new ArgumentException("Target save path must specify a file name.", nameof(targetSavePath));
                return full;
            }

            string resolved = TryResolveActiveSlotSavePath();
            if (string.IsNullOrWhiteSpace(resolved))
                throw new InvalidOperationException("No target save path provided and no valid active save slot is available.");
            return resolved;
        }

        private static string TryResolveActiveSlotSavePath()
        {
            try
            {
                return ResolveActiveSlotSavePathCore();
            }
            catch
            {
                return null;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string ResolveActiveSlotSavePathCore()
        {
            if (string.IsNullOrEmpty(UnityEngine.Application.persistentDataPath))
                return null;

            int slot = SaveSlots.currentSlot;
            if (slot < CoopSettingsLogic.MinSaveSlot || slot > CoopSettingsLogic.MaxVanillaSaveSlot)
                return null;

            return SaveSlots.GetSlotSavePath(slot);
        }

        private static byte[] BuildNeutralTemplateBytes(byte[] rawSourceBytes, SaveContainer source, bool approvedSoloStage)
        {
            byte[] templateBytes = rawSourceBytes;
            if ((templateBytes == null || templateBytes.Length == 0) && source != null)
            {
                using (var srcMs = new MemoryStream(4096))
                {
                    new BinaryFormatter().Serialize(srcMs, source);
                    templateBytes = srcMs.ToArray();
                }
            }

            // A privately approved Solo import is detached: malformed input must
            // never substitute a live Unity scene (including on the I/O worker).
            SaveContainer clone = approvedSoloStage ? ReadTrustedLocalSave(templateBytes)
                : ClientBootstrapSynthesizer.DeserializeOrCreateTemplate(templateBytes);
            ClientBootstrapSynthesizer.ResetPersonalState(clone);
            // Keep the genuine world clock and scene baseline, not the source
            // player's condition or old personal day sheets in a guest template.
            clone.food = 100f;
            clone.water = 100f;
            clone.sleep = 100f;
            clone.vitamins = 100f;
            clone.protein = 100f;
            clone.alcohol = 0f;
            clone.lastVisitedPort = -1;
            clone.dayLogs = new DaySheet[21];
            // WorldServer owns spawner cooldowns via world_ephemeral; sanitize active timers
            // and stale -999f markers while keeping a non-null array so LoadGame overwrites
            // any prior local session state cleanly.
            ClientBootstrapSynthesizer.SanitizeItemSpawnerCooldowns(clone);
            // Guests receive this template. Unknown imported mod values stay in the
            // server-only checkpoint sidecar and are restored on vanilla export.
            clone.modData.Clear();
            ClimateSaveBaseline.CopyNativeForFirstLoad(source?.modData, clone.modData);
            ShipyardNativeSchema.CopyNativeForFirstLoad(source, clone.modData);
            if (clone.savedObjects != null)
            {
                for (int i = clone.savedObjects.Count - 1; i >= 0; i--)
                {
                    SaveObjectData so = clone.savedObjects[i];
                    // The player's scene record is rebuilt from the authoritative
                    // bootstrap profile even when the new spawn is at the origin.
                    if (so == null || so.sceneIndex <= 0)
                    {
                        clone.savedObjects.RemoveAt(i);
                        continue;
                    }
                    if (so.sceneIndex > 0 && so.customization == null && !VanillaSaveImporter.HasTexture(so.texture, so.textures))
                    {
                        // Strip anchors, mooring ropes, and non-boat scene props that keep template extraSetting/position
                        clone.savedObjects.RemoveAt(i);
                        continue;
                    }
                    if (so.customization != null)
                        so.extraSetting = false;
                }
            }
            if (clone.savedPrefabs != null)
                clone.savedPrefabs.RemoveAll(CoopProfile.IsPersonalBelt);

            using (var ms = new MemoryStream(4096))
            {
                new BinaryFormatter().Serialize(ms, clone);
                return ms.ToArray();
            }
        }
    }
}
