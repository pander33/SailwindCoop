using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization.Formatters.Binary;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// 1-click converter between Sailwind's vanilla SaveContainer (single-player / PeerHost)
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

        internal static string PublishNewWorldPack(byte[] sourceSaveBytes, string preferredDestination, string worldName, Func<bool> canPublish)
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
                trustedLocal, sourceSaveBytes, stage, worldName, Guid.Empty, 1UL, privateOwnerTransfer: true);
            string configPath = Path.Combine(stage, "server.config.json");
            if (!CheckpointWriter.TryLoadLatestValidReadOnly(stage, out WorldDatabase state, out _, out GenerationManifest read) ||
                read.Generation != 1 || read.Generation != written.Generation || state.WorldEpoch != 1UL ||
                !state.IsDurableCommandWorld || state.RequiredDurableFeatures != DedicatedWorldProfile.RequiredFeatures ||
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
            byte[] sourceSaveBytes, string targetWorldDir, string worldName, Guid ownerPlayerId, ulong worldEpoch)
        {
            if (sourceSaveBytes == null || sourceSaveBytes.Length == 0)
                throw new ArgumentException("Source save bytes must not be empty.", nameof(sourceSaveBytes));
            if (string.IsNullOrWhiteSpace(targetWorldDir))
                throw new ArgumentException("Target world directory must not be empty.", nameof(targetWorldDir));

            SaveContainer source = ReadTrustedLocalSave(sourceSaveBytes);
            return ExportSaveContainerToWorldDirectoryAtEpoch(source, sourceSaveBytes, targetWorldDir, worldName, ownerPlayerId, worldEpoch);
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
            bool privateOwnerTransfer = false)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (string.IsNullOrWhiteSpace(targetWorldDir))
                throw new ArgumentException("Target world directory must not be empty.", nameof(targetWorldDir));

            if (worldEpoch == 0UL) throw new ArgumentOutOfRangeException(nameof(worldEpoch));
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
                privateOwnerTransfer, Guid.Empty, out byte[] neutralTemplate, () =>
                {
                    if (!string.IsNullOrWhiteSpace(worldName)) cfg.WorldName = worldName.Trim();
                    cfg.Save(Path.Combine(targetWorldDir, "server.config.json"));
                });

            // Preserve the established generic converter and its public behavior.
            cp.CreateFreshDurableCommandLayout(DedicatedWorldProfile.RequiredFeatures);
            cp.EnsureTemplate(neutralTemplate);
            return cp.WriteCheckpoint(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
        }

        internal static GenerationManifest StageVerifiedPrivateSolo(SaveContainer trustedLocal, byte[] sourceBytes,
            string directory, Guid worldId, string worldName, EmbeddedLocalOwnerPin owner, Action reserveApprovedStage,
            out string configDigest)
        {
            var cfg = new ServerConfig
            {
                WorldId = worldId.ToString("N"), WorldDirectory = ".", WorldName = worldName,
                ImportOwnerPlayerId = owner.PlayerId, PauseWhenEmpty = true, BackupIntervalMinutes = 60,
            };
            DedicatedGameplayPolicy.Apply(cfg);
            var db = ConvertTrustedSolo(trustedLocal, sourceBytes, cfg.WorldId, Guid.Empty, 1UL,
                privateOwnerTransfer: true, intendedPrivateRecipient: owner.PlayerId, out byte[] neutralTemplate);
            EmbeddedWorldOrigin.RecordNew(db, owner.PlayerId, owner.PublicKey);
            var snapshot = db.CloneSnapshot();
            // The detached conversion may materialize additional sidecars.
            // Check their literal filenames before the controller can reserve
            // even an empty directory or emit its first durable fence.
            CheckpointWriter.RequireSoloImportPathBudget(directory, snapshot);
            reserveApprovedStage();
            return CheckpointWriter.WriteFreshSoloImportGenesis(directory, snapshot, cfg, neutralTemplate, out configDigest);
        }

        private static WorldDatabase ConvertTrustedSolo(SaveContainer source, byte[] rawSourceBytes, string worldId,
            Guid ownerPlayerId, ulong worldEpoch, bool privateOwnerTransfer, Guid intendedPrivateRecipient,
            out byte[] neutralTemplate, Action afterTemplate = null)
        {
            var db = WorldDatabase.CreateDefault(worldId);
            db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
            db.WorldEpoch = worldEpoch;
            db.GameDay = Math.Max(1, source.day);
            VanillaExportState.CaptureCurrencyRates(db, source.currencyRates);
            VanillaExportState.CaptureModData(db, source.modData);
            neutralTemplate = BuildNeutralTemplateBytes(rawSourceBytes, source, intendedPrivateRecipient != Guid.Empty);
            afterTemplate?.Invoke();
            db.IsNewWorld = false;
            db.StartRegion = (source.currentCurrency >= 0 && source.currentCurrency <= 2) ? source.currentCurrency : 0;
            db.TimeOfDay = (float.IsNaN(source.time) || float.IsInfinity(source.time) || source.time < 0f) ? 10.0f : (source.time % 24f);
            db.Vessels.Clear();
            db.VesselByBoatIndex.Clear();
            db.Items.Clear();

            var boatByScene = new Dictionary<int, Guid>();
            bool hasPlayerObject = false;
            UnityEngine.Vector3 sourcePlayerPos = UnityEngine.Vector3.zero;
            UnityEngine.Quaternion sourcePlayerRot = UnityEngine.Quaternion.identity;
            if (source.savedObjects != null)
            {
                var factoryRopeScenes = new HashSet<int>();
                bool anyCustomizationSeen = false;
                bool anyExtraSeen = false;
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
                        continue;
                    }
                    if (obj.customization != null) anyCustomizationSeen = true;
                    if (obj.extraSetting) anyExtraSeen = true;
                    if (obj.extraSetting && obj.customization == null &&
                        VesselCatalogService.Default.TryGetVessel(obj.sceneIndex, out var hull) && !hull.IsHouse)
                        for (int child = 1; child <= 8; child++) factoryRopeScenes.Add(obj.sceneIndex + child);
                }

                // Factory hulls can have no customization. Their attached ropes also
                // have extraSetting set, and must not reserve a second vessel.
                bool IsSavedRope(SaveObjectData obj) =>
                    factoryRopeScenes.Contains(obj.sceneIndex) && VanillaSaveImporter.HasSavedMooringLength(obj.extraValue, obj.extraValue1) &&
                    !VesselCatalogService.Default.TryGetVessel(obj.sceneIndex, out _);
                var reservedBoatIndices = new HashSet<ushort>();
                // Pass 1: reserve explicit positive scene indices of owned boats so fallback allocations cannot collide.
                for (int i = 0; i < source.savedObjects.Count; i++)
                {
                    SaveObjectData obj = source.savedObjects[i];
                    if (obj == null || obj.sceneIndex <= 0 || obj.sceneIndex >= ushort.MaxValue ||
                        WorldPortCatalog.IsHouseSceneIndex((ushort)obj.sceneIndex)) continue;
                    bool isOwnedBoat = anyCustomizationSeen ? (obj.customization != null && obj.extraSetting)
                                     : anyExtraSeen ? obj.extraSetting && !IsSavedRope(obj)
                                     : true;
                    if (isOwnedBoat)
                        reservedBoatIndices.Add((ushort)obj.sceneIndex);
                }

                var assignedDirect = new HashSet<ushort>();
                for (int i = 0; i < source.savedObjects.Count; i++)
                {
                    SaveObjectData obj = source.savedObjects[i];
                    if (obj == null || obj.sceneIndex <= 0 || obj.sceneIndex >= ushort.MaxValue ||
                        WorldPortCatalog.IsHouseSceneIndex((ushort)obj.sceneIndex)) continue;
                    bool isOwnedBoat = anyCustomizationSeen ? (obj.customization != null && obj.extraSetting)
                                     : anyExtraSeen ? obj.extraSetting && !IsSavedRope(obj)
                                     : true;
                    if (!isOwnedBoat) continue;

                    ushort boatIdx;
                    if (assignedDirect.Add((ushort)obj.sceneIndex))
                    {
                        boatIdx = (ushort)obj.sceneIndex;
                    }
                    else
                    {
                        int attempts = 0;
                        do
                        {
                            if (++attempts > ushort.MaxValue)
                                throw new InvalidOperationException("Exhausted boat indices while exporting save world.");
                            boatIdx = db.AllocateBoatIndex();
                        }
                        while (reservedBoatIndices.Contains(boatIdx) || db.VesselByBoatIndex.ContainsKey(boatIdx));
                        reservedBoatIndices.Add(boatIdx);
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
            ownerState.FoodDebt = source.foodDebt > 0f ? VanillaOwnerImport.FiniteOr(source.foodDebt, 100f) : 100f;
            ownerState.Water = VanillaOwnerImport.FiniteOr(source.water, 100f);
            ownerState.Sleep = VanillaOwnerImport.FiniteOr(source.sleep, 100f);
            ownerState.SleepDebt = source.sleepDebt > 0f ? VanillaOwnerImport.FiniteOr(source.sleepDebt, 100f) : 100f;
            ownerState.Vitamins = source.vitamins > 0f ? VanillaOwnerImport.FiniteOr(source.vitamins, 100f) : 100f;
            ownerState.Protein = source.protein > 0f ? VanillaOwnerImport.FiniteOr(source.protein, 100f) : 100f;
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
                    if (obj == null || obj.sceneIndex <= 0 || obj.sceneIndex >= ushort.MaxValue) continue;
                    ushort houseIdx = (ushort)obj.sceneIndex;
                    if (!WorldPortCatalog.IsHouseSceneIndex(houseIdx) || !obj.extraSetting) continue;
                    if (importedHouseCrewId == Guid.Empty)
                        importedHouseCrewId = db.GetOrCreateGlobalSingleCrew().CrewId;
                    db.OwnedHouses[houseIdx] = importedHouseCrewId;
                    if (ownerPlayerId != Guid.Empty)
                        db.OwnedHouseOriginalBuyers[houseIdx] = ownerPlayerId;
                    importedAnyHouse = true;
                }
                if (importedAnyHouse || db.OwnedHouses.Count > 0)
                    db.PersistHousesSidecar();

                // Pass 2: extract moored dock ropes and lowered anchors belonging to exported vessels.
                for (int i = 0; i < source.savedObjects.Count; i++)
                {
                    SaveObjectData obj = source.savedObjects[i];
                    if (obj == null ||
                        obj.sceneIndex <= 0 ||
                        obj.sceneIndex >= ushort.MaxValue ||
                        obj.customization != null ||
                        obj.texture != null ||
                        obj.textures != null ||
                        !obj.extraSetting ||
                        WorldPortCatalog.IsHouseSceneIndex((ushort)obj.sceneIndex))
                        continue;

                    VesselRecord ownerVessel = null;
                    int offset = -1;
                    foreach (var kv in boatByScene)
                    {
                        int candidateOffset = obj.sceneIndex - kv.Key - 1;
                        if (candidateOffset >= 0 && candidateOffset < 10 &&
                            db.Vessels.TryGetValue(kv.Value, out VesselRecord candidate))
                        {
                            float distSq = (obj.position - candidate.RealPos).sqrMagnitude;
                            if (distSq <= 120f * 120f)
                            {
                                ownerVessel = candidate;
                                offset = candidateOffset;
                                break;
                            }
                        }
                    }
                    if (ownerVessel == null) continue;

                    bool savedRope = offset < 8 && VanillaSaveImporter.HasSavedMooringLength(obj.extraValue, obj.extraValue1);
                    if (!savedRope && obj.extraValue > 0.001f && obj.extraValue <= 1.05f && !ownerVessel.AnchorSet)
                    {
                        ownerVessel.AnchorSet = true;
                        ownerVessel.AnchorLength = obj.extraValue;
                        continue;
                    }

                    if (savedRope || (offset < 8 && Math.Abs(obj.extraValue) <= 0.001f))
                    {
                        float dist = UnityEngine.Vector3.Distance(ownerVessel.RealPos, obj.position);
                        ownerVessel.Moorings.Add(new MooringLinkDto
                        {
                            MooringIndex = (byte)offset,
                            IsVesselTarget = false,
                            TargetDockId = 0,
                            TargetBoatIndex = 0,
                            TargetCleatIndex = 0,
                            SpringLength = savedRope ? obj.extraValue1 : Math.Max(1.5f, dist * 1.05f),
                            IsActive = true,
                            TargetRealPos = obj.position,
                        });
                    }
                }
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

            if (ownerRecord == null)
                VanillaOwnerImport.Capture(db, ownerState, ownerJournal, privateWallet: privateOwnerTransfer,
                    pendingAssetCrewId: pendingAssetCrew?.CrewId ?? Guid.Empty);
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

            int count = Math.Min(customization.sails.Count, VesselManifestDto.MaxSails);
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

            return AtomicSaveFile.PreparedSlot.Stage(ResolveTargetSavePath(targetSavePath),
                keepPersonalBytes: playerId != Guid.Empty, preservePersonalBytes =>
                    SynthesizeSaveBytesFromDatabase(db, templateBytes, playerId, preservePersonalBytes, liveOverlay),
                preserveBackup);
        }

        private static byte[] SynthesizeSaveBytesFromDatabase(
            WorldDatabase db,
            byte[] templateBytes,
            Guid targetPlayerId,
            byte[] preservePersonalBytes = null,
            LiveSceneExportOverlay liveOverlay = null)
        {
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

            byte[] bootstrapRaw = db.BuildJoinBootstrapRaw(player, db.ServerTick, fullWorldExport: true);
            JoinBootstrapData bootstrap = JoinBootstrapCodec.Decode(bootstrapRaw);
            List<MissionEntry> journal = null;
            if (bootstrap.Player != null && db.Crews.TryGetValue(bootstrap.Player.CrewId, out CrewRecord crew) &&
                crew.SavedMissions != null && crew.SavedMissions.Count > 0)
                journal = crew.SavedMissions;
            return ClientBootstrapSynthesizer.SynthesizeSaveBytesForExportFromDatabase(templateBytes, bootstrap,
                preservePersonalBytes, liveOverlay, VanillaExportState.ReadModData(db), db.CurrencyRates,
                VanillaExportState.HasImportedCurrencyRates(db), journal,
                ServerModCompatCoordinator.ReadVanillaMarketForExport(db));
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
            // Guests receive this template. Unknown imported mod values stay in the
            // server-only checkpoint sidecar and are restored on vanilla export.
            clone.modData.Clear();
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
                    if (so.sceneIndex > 0 && so.customization == null && so.texture == null && so.textures == null)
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
