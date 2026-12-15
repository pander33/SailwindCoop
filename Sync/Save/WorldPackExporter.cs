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
        {
            if (sourceSaveBytes == null || sourceSaveBytes.Length == 0)
                throw new ArgumentException("Source save bytes must not be empty.", nameof(sourceSaveBytes));
            if (string.IsNullOrWhiteSpace(targetWorldDir))
                throw new ArgumentException("Target world directory must not be empty.", nameof(targetWorldDir));

            SaveContainer source;
            using (var ms = new MemoryStream(sourceSaveBytes, false))
                source = (SaveContainer)new BinaryFormatter().Deserialize(ms);

            return ExportSaveContainerToWorldDirectory(source, sourceSaveBytes, targetWorldDir, worldName, ownerPlayerId);
        }

        public static GenerationManifest ExportSaveContainerToWorldDirectory(
            SaveContainer source,
            byte[] rawSourceBytes,
            string targetWorldDir,
            string worldName = null,
            Guid ownerPlayerId = default(Guid))
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (string.IsNullOrWhiteSpace(targetWorldDir))
                throw new ArgumentException("Target world directory must not be empty.", nameof(targetWorldDir));

            Directory.CreateDirectory(targetWorldDir);

            ServerConfig cfg = ServerConfig.LoadOrCreate(targetWorldDir);
            if (!string.IsNullOrWhiteSpace(worldName))
                cfg.WorldName = worldName.Trim();
            cfg.Save(Path.Combine(targetWorldDir, "server.config.json"));

            byte[] neutralTemplate = BuildNeutralTemplateBytes(rawSourceBytes, source);

            WorldDatabase db = WorldDatabase.CreateDefault(cfg.WorldId);
            db.IsNewWorld = false;
            db.StartRegion = (source.currentCurrency >= 0 && source.currentCurrency <= 2) ? source.currentCurrency : 0;
            db.GameDay = Math.Max(1, source.day);
            db.TimeOfDay = (float.IsNaN(source.time) || float.IsInfinity(source.time) || source.time < 0f) ? 10.0f : (source.time % 24f);
            db.Vessels.Clear();
            db.VesselByBoatIndex.Clear();
            db.Items.Clear();

            var boatByScene = new Dictionary<int, Guid>();
            bool hasPlayerObject = false;
            if (source.savedObjects != null)
            {
                bool anyCustomizationSeen = false;
                bool anyExtraSeen = false;
                for (int i = 0; i < source.savedObjects.Count; i++)
                {
                    SaveObjectData obj = source.savedObjects[i];
                    if (obj == null) continue;
                    if (obj.sceneIndex == 0)
                    {
                        hasPlayerObject = true;
                        db.DefaultSpawnPos = obj.position;
                        db.DefaultSpawnRot = obj.rotation;
                        continue;
                    }
                    if (obj.customization != null) anyCustomizationSeen = true;
                    if (obj.extraSetting) anyExtraSeen = true;
                }

                var reservedBoatIndices = new HashSet<ushort>();
                // Pass 1: reserve explicit positive scene indices of owned boats so fallback allocations cannot collide.
                for (int i = 0; i < source.savedObjects.Count; i++)
                {
                    SaveObjectData obj = source.savedObjects[i];
                    if (obj == null || obj.sceneIndex <= 0 || obj.sceneIndex >= ushort.MaxValue ||
                        WorldPortCatalog.IsHouseSceneIndex((ushort)obj.sceneIndex)) continue;
                    bool isOwnedBoat = anyCustomizationSeen ? (obj.customization != null && obj.extraSetting)
                                     : anyExtraSeen ? obj.extraSetting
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
                                     : anyExtraSeen ? obj.extraSetting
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

            if (source.playerCurrency != null)
                Array.Copy(source.playerCurrency, db.ImportedPlayerCurrency, Math.Min(db.ImportedPlayerCurrency.Length, source.playerCurrency.Length));
            if (source.playerReputation != null)
                Array.Copy(source.playerReputation, db.ImportedPlayerReputation, Math.Min(db.ImportedPlayerReputation.Length, source.playerReputation.Length));
            db.ImportedCurrencyClaimed = ownerPlayerId != Guid.Empty;

            PlayerRecord ownerRecord = null;
            if (ownerPlayerId != Guid.Empty)
            {
                ownerRecord = db.GetOrCreatePlayer(ownerPlayerId, "", "");
                if (source.playerCurrency != null)
                    Array.Copy(source.playerCurrency, ownerRecord.Currencies, Math.Min(ownerRecord.Currencies.Length, source.playerCurrency.Length));
                ownerRecord.CurrentCurrency = Math.Max(0, Math.Min(ownerRecord.Currencies.Length - 1, source.currentCurrency));
                if (source.playerReputation != null)
                    Array.Copy(source.playerReputation, ownerRecord.Reputation, Math.Min(ownerRecord.Reputation.Length, source.playerReputation.Length));
                ownerRecord.Food = source.food;
                ownerRecord.FoodDebt = source.foodDebt > 0f ? source.foodDebt : 100f;
                ownerRecord.Water = source.water;
                ownerRecord.Sleep = source.sleep;
                ownerRecord.SleepDebt = source.sleepDebt > 0f ? source.sleepDebt : 100f;
                ownerRecord.Vitamins = source.vitamins > 0f ? source.vitamins : 100f;
                ownerRecord.Protein = source.protein > 0f ? source.protein : 100f;
                ownerRecord.Alcohol = source.alcohol;
                ownerRecord.Tobacco = source.tobaccoWhite;
                ownerRecord.TobaccoGreen = source.tobaccoGreen;
                ownerRecord.TobaccoBlack = source.tobaccoBlack;
                ownerRecord.TobaccoBrown = source.tobaccoBrown;
                ownerRecord.LastVisitedPort = (source.lastVisitedPort >= -1 && source.lastVisitedPort <= short.MaxValue)
                    ? (short)source.lastVisitedPort
                    : (short)-1;
                if (hasPlayerObject)
                {
                    ownerRecord.SupportPos = db.DefaultSpawnPos;
                    ownerRecord.SupportRot = db.DefaultSpawnRot;
                }
                ownerRecord.HasCompletedInitialSpawn = true;
                if (db.Crews.TryGetValue(ownerRecord.CrewId, out CrewRecord ownerCrew))
                {
                    ownerCrew.UseSharedTreasury = false;
                    ownerCrew.StarterGrantClaimed = true;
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
            db.PersistSpawnSidecar();

            if (source.savedObjects != null)
            {
                Guid importedHouseCrewId = ownerRecord != null ? ownerRecord.CrewId : Guid.Empty;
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

                    if (obj.extraValue > 0.001f && obj.extraValue <= 1.05f && !ownerVessel.AnchorSet)
                    {
                        ownerVessel.AnchorSet = true;
                        ownerVessel.AnchorLength = obj.extraValue;
                        continue;
                    }

                    if (offset < 8 && Math.Abs(obj.extraValue) <= 0.001f)
                    {
                        float dist = UnityEngine.Vector3.Distance(ownerVessel.RealPos, obj.position);
                        ownerVessel.Moorings.Add(new MooringLinkDto
                        {
                            MooringIndex = (byte)offset,
                            IsVesselTarget = false,
                            TargetDockId = 0,
                            TargetBoatIndex = 0,
                            TargetCleatIndex = 0,
                            SpringLength = Math.Max(1.5f, dist * 1.05f),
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

                    Guid deckVesselId = Guid.Empty;
                    bool onDeck = sp.itemParentObject > 0 && boatByScene.TryGetValue(sp.itemParentObject, out deckVesselId);
                    bool isBelt = CoopProfile.IsPersonalBelt(sp);
                    bool inCrate = !isBelt && sp.crateId > 0;
                    ItemPlacementKind placement = isBelt
                        ? ItemPlacementKind.PlayerBelt
                        : (inCrate ? ItemPlacementKind.Container : (onDeck ? ItemPlacementKind.VesselDeck : ItemPlacementKind.WorldShore));

                    byte slotKey = sp.inventorySlot >= 0 && sp.inventorySlot <= 255 ? (byte)sp.inventorySlot : (byte)0;
                    if (isBelt && ownerRecord != null && slotKey < ownerRecord.BeltItemIds.Length)
                        ownerRecord.BeltItemIds[slotKey] = itemId;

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

            using (var cp = new CheckpointWriter(targetWorldDir))
            {
                cp.AcquireWorldLock();
                cp.EnsureTemplate(neutralTemplate, overwrite: true);
                return cp.WriteCheckpoint(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
            }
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
            if (string.IsNullOrWhiteSpace(sourceWorldDir))
                throw new ArgumentException("Source world directory must not be empty.", nameof(sourceWorldDir));
            if (string.IsNullOrWhiteSpace(outputSavePath))
                throw new ArgumentException("Output save path must not be empty.", nameof(outputSavePath));

            using (var cp = new CheckpointWriter(sourceWorldDir))
            using (var wal = new WalJournal(sourceWorldDir))
            {
                cp.AcquireWorldLock();
                cp.EnsureTemplate();
                if (!cp.TryLoadLatestValid(out WorldDatabase db, out _, out GenerationManifest manifest))
                    throw new InvalidDataException("No valid checkpoint found in " + sourceWorldDir);

                var receipts = new ReceiptCache();
                var econ = new EconomyEngine(db, wal, receipts);
                wal.OpenAndScan(manifest.LastOperationId, out List<WalRecord> replay);
                for (int i = 0; i < replay.Count; i++)
                    econ.ApplyWalReplay(replay[i]);

                byte[] saveBytes = SynthesizeSaveBytesFromDatabase(db, cp.TemplateBytes, Guid.Empty);
                WriteSaveBytes(outputSavePath, saveBytes, preserveBackup: false);
            }
        }

        public static string ExportDatabaseToSave(
            WorldDatabase db,
            string targetSavePath = null,
            byte[] templateBytes = null,
            Guid playerId = default(Guid),
            bool preserveBackup = false,
            LiveSceneExportOverlay liveOverlay = null)
        {
            if (db == null)
                throw new ArgumentNullException(nameof(db));

            string resolvedPath = ResolveTargetSavePath(targetSavePath);
            byte[] preservePersonalBytes = null;
            if (playerId != Guid.Empty && File.Exists(resolvedPath))
            {
                try { preservePersonalBytes = File.ReadAllBytes(resolvedPath); } catch { preservePersonalBytes = null; }
            }
            byte[] saveBytes = SynthesizeSaveBytesFromDatabase(db, templateBytes, playerId, preservePersonalBytes, liveOverlay);
            WriteSaveBytes(resolvedPath, saveBytes, preserveBackup);
            return resolvedPath;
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
            return ClientBootstrapSynthesizer.SynthesizeSaveBytesForExportWithLiveOverlay(templateBytes, bootstrap, preservePersonalBytes, liveOverlay);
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

        private static void WriteSaveBytes(string outputSavePath, byte[] saveBytes, bool preserveBackup)
        {
            if (string.IsNullOrWhiteSpace(outputSavePath))
                throw new ArgumentException("Output save path must not be empty.", nameof(outputSavePath));
            if (saveBytes == null || saveBytes.Length == 0)
                throw new InvalidDataException("Synthesized save bytes must not be empty.");

            string dir = Path.GetDirectoryName(outputSavePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            AtomicSaveFile.Write(outputSavePath, s => s.Write(saveBytes, 0, saveBytes.Length),
                preserveBackup: preserveBackup || AtomicSaveFile.PreserveSlotBackup(outputSavePath));
        }

        private static byte[] BuildNeutralTemplateBytes(byte[] rawSourceBytes, SaveContainer source)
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

            SaveContainer clone = ClientBootstrapSynthesizer.DeserializeOrCreateTemplate(templateBytes);
            ClientBootstrapSynthesizer.ResetPersonalState(clone);
            if (clone.savedObjects != null)
            {
                for (int i = clone.savedObjects.Count - 1; i >= 0; i--)
                {
                    SaveObjectData so = clone.savedObjects[i];
                    if (so == null || so.sceneIndex < 0)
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
